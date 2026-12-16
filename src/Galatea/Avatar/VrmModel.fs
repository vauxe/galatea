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
    let private mirror (v: Vector3) = Vector3(-v.X, v.Y, v.Z)

    let private position v =
        let p = mirror v * scale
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

    let private skeleton (doc: Document) (nodes: JsonElement array) =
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

        let world = Array.map translation nodes
        let order = Queue<int>()

        for i = 0 to n - 1 do
            if parents[i] < 0 then
                order.Enqueue i

        let mutable visited = 0

        while order.Count > 0 do
            let i = order.Dequeue()
            visited <- visited + 1

            for child in children[i] do
                world[child] <- world[child] + world[i]
                order.Enqueue child

        require (visited = n) "Cycle in node hierarchy."

        let bones =
            nodes
            |> Array.mapi (fun i node -> Bone.simple (text "name" $"node{i}" node) (position world[i]) parents[i])

        let mutable jointBudget = 1000000

        let skins =
            array 10000 "skins" doc.Root
            |> Array.map (fun skin ->
                let joints = array n "joints" skin |> Array.map integer
                jointBudget <- jointBudget - joints.Length
                require (joints.Length > 0 && jointBudget >= 0) "Invalid skin joint count."

                for j in joints do
                    at bones j |> ignore

                let ibm = prop "inverseBindMatrices" skin

                if not (missing ibm) then
                    let a = doc.Accessor (integer ibm) "MAT4"
                    require (a.Count = joints.Length) "Mismatched inverseBindMatrices count."

                    for i = 0 to joints.Length - 1 do
                        checkBind (-world[joints[i]]) (Array.init 16 (fun k -> a.Float(i, k)))
                else
                    // glTF defaults omitted inverse bind matrices to identity.
                    for j in joints do
                        require
                            (world[j].Length() <= 1e-3f)
                            "Identity inverse bind matrix requires a joint at the origin."

                joints)

        bones, children, skins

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

    // Legacy Unity MToon vectors are sRGB. Native diffuse upload decodes sRGB,
    // whereas the authored shade uniform and outline shader consume linear RGB.
    let private linear x =
        if x <= 0.04045f then
            x / 12.92f
        else
            ((x + 0.055f) / 1.055f) ** 2.4f

    let private gamma x =
        if x <= 0.0031308f then
            12.92f * x
        else
            1.055f * x ** (1.f / 2.4f) - 0.055f

    let private rgb convert (v: Vector4) =
        Vector3(convert v.X, convert v.Y, convert v.Z)

    let private materials (doc: Document) vrm =
        let descriptions = array Model.maximumMaterials "materials" doc.Root
        let properties = array Model.maximumMaterials "materialProperties" vrm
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
                let xform = info |> prop "extensions" |> prop "KHR_texture_transform"
                require (intProp "texCoord" (intProp "texCoord" 0 info) xform = 0) "Only TEXCOORD_0 is supported."
                let st = optional vec4 "_MainTex" (Vector4(0.f, 0.f, 1.f, 1.f)) v

                let offset, size =
                    if missing xform then
                        // Unity's V origin is at the bottom of the texture.
                        Vector2(st.X, 1.f - st.W - st.Y), Vector2(st.Z, st.W)
                    else
                        optional vec2 "offset" Vector2.Zero xform, optional vec2 "scale" Vector2.One xform

                uv[i] <-
                    Matrix3x2.CreateScale(size)
                    * Matrix3x2.CreateRotation(-floatProp "rotation" 0.f xform)
                    * Matrix3x2.CreateTranslation(offset)

                let fallback = optional vec4 "baseColorFactor" Vector4.One pbr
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
                    | 2.f -> AlphaPolicy.Blend, 3000
                    | 3.f -> AlphaPolicy.BlendWithDepth, 2501
                    | _ -> invalid "Unknown _BlendMode."

                let cull =
                    match floatProp "_CullMode" (if flag "doubleSided" false gltf then 0.f else 2.f) f with
                    | 0.f -> CullMode.None
                    | 1.f -> CullMode.Front
                    | 2.f -> CullMode.Back
                    | _ -> invalid "Unknown _CullMode."

                let width = floatProp "_OutlineWidth" 0.5f f

                let outline =
                    match floatProp "_OutlineWidthMode" 0.f f with
                    | 0.f -> OutlineMode.None
                    | 1.f -> OutlineMode.World(width * 0.01f * scale)
                    | 2.f -> OutlineMode.Screen(width * 0.005f)
                    | _ -> invalid "Unknown _OutlineWidthMode."

                let edge = optional vec4 "_OutlineColor" Vector4.UnitW v
                let edgeRgb = rgb (fun x -> linear (Math.Clamp(x, 0.f, 1.f))) edge
                let shift = floatProp "_ShadeShift" 0.f f
                let toony = floatProp "_ShadeToony" 0.9f f

                require
                    (abs shift <= 1.f && toony >= 0.f && toony <= 1.f && width >= 0.f)
                    "Invalid MToon transition or width."

                let halfWidth = (1.f - shift) * (1.f - toony) * 0.5f
                let renderQueue = intProp "renderQueue" -1 p
                let texture = image (intProp "_MainTex" (intProp "index" -1 info) t)
                let sphere = image (intProp "_SphereAdd" -1 t)
                maskSlots[i] <- intProp "_OutlineWidthTexture" -1 t

                if texture >= 0 && alpha <> AlphaPolicy.Opaque then
                    retainAlpha.Add texture |> ignore

                let mtoon =
                    {
                        AlphaPolicy = alpha
                        CullMode = cull
                        RenderQueue = if renderQueue = -1 then queue else renderQueue
                        ShadeColor = rgb linear (optional vec4 "_ShadeColor" Vector4.One v)
                        ShadeShift = -shift - halfWidth
                        ShadeToony = 1.f - halfWidth
                        MatcapFactor = if sphere < 0 then 0.f else 1.f
                        AuthoredCompositing = true
                        Outline = outline
                        OutlineMixed = floatProp "_OutlineColorMode" 0.f f = 1.f
                    }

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
                    EdgeEnabled = outline <> OutlineMode.None && width > 0.f
                    EdgeSize = 1.f
                    EdgeColor = Vector4(edgeRgb, edge.W)
                })

        let textures, parts =
            Model.prepareTextures budget retainAlpha.Contains (images.ToArray()) parts
        // Reuse the decode cache, but keep mask-only images out of the GPU texture array.
        let masks = Array.map image maskSlots
        parts, textures, uv, masks, images

    let private red (image: TextureImage) (uv: Vector2) =
        let coord u size =
            let p = (u - floor u) * float32 size - 0.5f
            let i = int (floor p)
            struct ((i + size) % size, (i + 1) % size, p - floor p)

        let struct (x, x1, tx) = coord uv.X image.Width
        let struct (y, y1, ty) = coord uv.Y image.Height

        let row j =
            (1.f - tx) * float32 image[x, j].R + tx * float32 image[x1, j].R

        ((1.f - ty) * row y + ty * row y1) / 255.f

    // Group primitives per instance (and thus per skin), excluding only index range and material.
    let private signature (attributes: JsonElement) =
        attributes.EnumerateObject()
        |> Seq.map (fun a -> a.Name, integer a.Value)
        |> Seq.sortBy fst
        |> Seq.toList

    let private geometry (doc: Document) vrm (nodes: JsonElement array) (bones: Bone array) (skins: int array array) =
        let parts, textures, transforms, masks, maskImages = materials doc vrm
        let meshes = array 10000 "meshes" doc.Root

        let groups =
            array Model.maximumMorphs "blendShapeGroups" (prop "blendShapeMaster" vrm)

        let mutable bindsLeft = Model.maximumMorphEntries

        let bindings =
            groups
            |> Array.map (fun group ->
                let binds = array Model.maximumMorphEntries "binds" group
                bindsLeft <- bindsLeft - binds.Length
                require (bindsLeft >= 0) "Too many blend shape binds."

                binds
                |> Array.map (fun bind ->
                    let mesh = intProp "mesh" -1 bind
                    at meshes mesh |> ignore
                    let target = intProp "index" -1 bind
                    require (target >= 0 && target < 10000) "Invalid blend shape target."
                    struct (mesh, target, floatProp "weight" 0.f bind / 100.f)))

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

        let instance node meshIndex =
            let mesh = at meshes meshIndex
            let skin = intProp "skin" -1 nodes[node]
            let joints = if skin = -1 then [||] else at skins skin
            // Skinned positions already share the joints' bind space.
            let offset = if skin < 0 then bones[node].Position else Vector3.Zero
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
            let retained = ResizeArray<int * float32 * ResizeArray<struct (int * Vector3)>>()

            for k = 0 to targetCount - 1 do
                let weight = if defaults.Length = 0 then 0.f else defaults[k]
                let key = struct (meshIndex, k)

                if weight <> 0.f || targets.ContainsKey key then
                    require (retained.Count + morphs.Count + groups.Length < Model.maximumMorphs) "Too many morphs."
                    retained.Add(k, weight, ResizeArray())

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
                require (positions.Kind = 5126) "POSITION must be FLOAT."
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

                let start = vertices.Count
                let baseUV = Array.zeroCreate<Vector2> count
                let original = Array.create count -1
                let variants = Dictionary<struct (int * Matrix3x2 * int), int>()
                let copies = Dictionary<int, ResizeArray<int>>()

                let generated =
                    if normals.IsNone then
                        Array.zeroCreate<Vector3> count
                    else
                        [||]

                for i = 0 to count - 1 do
                    let pos = position (positions.Vec3 i) + offset

                    let normal =
                        match normals with
                        | Some a ->
                            let v = mirror (a.Vec3 i)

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
                        | _ -> [| node |], [| 1.f |]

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

                    if first >= 0 && masks[first] = mask && transforms[first] = transform then
                        start + i
                    else
                        let key = struct (i, transform, mask)

                        match variants.TryGetValue key with
                        | true, k -> k
                        | false, _ ->
                            let uv = Vector2.Transform(baseUV[i], transform)
                            require (Single.IsFinite(uv.LengthSquared())) "Invalid transformed UV."

                            let vertex =
                                { vertices[start + i] with
                                    UV = uv
                                    EdgeScale = if mask < 0 then 1.f else red maskImages[mask] uv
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
                        range.Add(variant material b)
                        range.Add(variant material c)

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

                for k, _, offsets in retained do
                    let index = prop "POSITION" shape[k]

                    if not (missing index) then
                        let a = doc.Accessor (integer index) "VEC3"
                        require (a.Count = count && a.Kind = 5126) "Invalid morph accessor."

                        let sample i =
                            let delta = a.Vec3 i

                            if delta.LengthSquared() > 1e-12f then
                                let d = position delta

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

            let names = array 10000 "targetNames" (prop "extras" mesh)

            for k, weight, offsets in retained do
                match targets.TryGetValue(struct (meshIndex, k)) with
                | true, list -> list.Add morphs.Count
                | false, _ -> ()

                let name =
                    if k < names.Length then
                        stringValue names[k]
                    else
                        $"mesh{meshIndex}.{k}"

                morphs.Add
                    { Morph.vertex name (offsets.ToArray()) with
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

        let presets = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

        for i = 0 to groups.Length - 1 do
            let offsets = ResizeArray<struct (int * float32)>()

            for struct (mesh, k, weight) in bindings[i] do
                let references = targets[struct (mesh, k)]
                require (references.Count > 0) "Blend shape references a missing target."

                for m in references do
                    countEntry ()
                    offsets.Add(struct (m, weight))

            let group = groups[i]
            let preset = text "presetName" "unknown" group
            let name = text "name" preset group

            let key =
                if String.Equals(preset, "unknown", StringComparison.OrdinalIgnoreCase) then
                    name
                else
                    preset

            presets.TryAdd(key, morphs.Count) |> ignore

            morphs.Add
                {
                    Name = name
                    Data = MorphData.Group(offsets.ToArray())
                    DefaultWeight = 0.f
                }

        vertices.ToArray(), indices, parts, textures, morphs.ToArray(), presets

    let parse (bytes: byte array) =
        Glb.read bytes (fun root bin ->
            let extensions = prop "extensions" root
            let vrm = prop "VRM" extensions
            require (missing (prop "VRMC_vrm" extensions)) "VRM 1.0 (VRMC_vrm) is unsupported."

            require
                (vrm.ValueKind = JsonValueKind.Object
                 && (text "specVersion" "0.0" vrm).StartsWith("0.", StringComparison.Ordinal))
                "Expected a VRM 0.x model (extensions.VRM)."

            for ext in array 256 "extensionsRequired" root do
                match ext.GetString() with
                | "VRM"
                | "KHR_texture_transform"
                | "KHR_materials_unlit" -> ()
                | name -> invalid $"Unsupported required extension: {name}."

            let doc = Glb.document root bin
            let nodes = array Model.maximumBones "nodes" root
            let bones, children, skins = skeleton doc nodes

            let vertices, indices, parts, images, morphs, presets =
                geometry doc vrm nodes bones skins

            let slots = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

            for binding in array 10000 "humanBones" (prop "humanoid" vrm) do
                let index = intProp "node" -1 binding
                at nodes index |> ignore
                slots[text "bone" "" binding] <- index

            let gaze =
                match text "lookAtTypeName" "Bone" (prop "firstPerson" vrm) with
                | "Bone" -> GazeMode.Bone
                | "BlendShape" -> GazeMode.Expression
                | _ -> invalid "Unknown VRM gaze mode."

            let rig =
                RigBindings.resolve
                    (fun key _ -> slots.GetValueOrDefault(key, -1))
                    (fun key _ -> presets.GetValueOrDefault(key, -1))
                    gaze
                    (springs bones children (prop "secondaryAnimation" vrm))

            let low = Array.minBy (fun (v: Vertex) -> v.Position.Y) vertices
            let high = Array.maxBy (fun (v: Vertex) -> v.Position.Y) vertices
            let height = high.Position.Y - low.Position.Y
            require (Single.IsFinite height && height > 0.f) "Invalid model height."

            {
                Name = text "title" "VRM" (prop "meta" vrm)
                SourceSha256 = Some(Convert.ToHexString(SHA256.HashData bytes))
                Portrait = PortraitRig.ofHumanoid bones height rig.Humanoid
                Rig = rig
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
