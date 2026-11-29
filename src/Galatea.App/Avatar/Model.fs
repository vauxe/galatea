namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text
open System.Security.Cryptography

[<Struct>]
type Sdef =
    { Center: Vector3
      Radius0: Vector3
      Radius1: Vector3 }

[<Struct>]
type Vertex =
    { Position: Vector3
      Normal: Vector3
      UV: Vector2
      Bones: int array
      Weights: float32 array
      Sdef: Sdef option
      EdgeScale: float32 }

type Material =
    { Name: string
      Diffuse: Vector4
      Texture: int
      Specular: Vector3
      Shininess: float32
      Ambient: Vector3
      SphereTexture: int
      SphereMode: int
      ToonTexture: int
      First: int
      Count: int
      DoubleSided: bool
      EdgeEnabled: bool
      EdgeSize: float32
      EdgeColor: Vector4 }

[<Struct>]
type IkLink =
    { Bone: int
      HasLimits: bool
      MinimumAngle: Vector3
      MaximumAngle: Vector3 }

type IkChain =
    { Target: int
      LoopCount: int
      LimitAngle: float32
      Links: IkLink array }

type Bone =
    { Name: string
      Position: Vector3
      Parent: int
      DeformLayer: int
      AfterPhysics: bool
      RotationSource: int
      RotationWeight: float32
      TranslationSource: int
      TranslationWeight: float32
      TailOffset: Vector3
      TailBone: int
      Ik: IkChain option }

[<Struct>]
type BoneMorphOffset =
    { Bone: int
      Translation: Vector3
      Rotation: Quaternion }

[<Struct>]
type MaterialMorphOffset =
    { Material: int
      IsAdditive: bool
      Diffuse: Vector4
      Specular: Vector3
      Shininess: float32
      Ambient: Vector3
      EdgeColor: Vector4
      EdgeSize: float32
      TextureTint: Vector4 }

[<RequireQualifiedAccess>]
type MorphData =
    | Vertex of (int * Vector3) array
    | Uv of (int * Vector2) array
    | Bone of BoneMorphOffset array
    | Group of (int * float32) array
    | Material of MaterialMorphOffset array
    | AdditionalUv

type Morph = { Name: string; Data: MorphData }


[<Struct>]
type RigidBody =
    { Name: string
      Bone: int
      Group: byte
      CollisionMask: uint16
      Shape: byte
      Size: Vector3
      Position: Vector3
      Rotation: Vector3
      Mass: float32
      LinearDamping: float32
      AngularDamping: float32
      Mode: byte }

[<Struct>]
type RigidJoint =
    { Name: string
      BodyA: int
      BodyB: int
      Position: Vector3
      Rotation: Vector3
      RotationMin: Vector3
      RotationMax: Vector3
      SpringRotation: Vector3 }

type Model =
    { Name: string
      SourceSha256: string option
      Vertices: Vertex array
      Indices: int array
      Textures: TextureImage array
      Materials: Material array
      Bones: Bone array
      Morphs: Morph array
      RigidBodies: RigidBody array
      Joints: RigidJoint array
      Height: float32 }

module Bone =
    let simple name position parent =
        { Name = name
          Position = position
          Parent = parent
          DeformLayer = 0
          AfterPhysics = false
          RotationSource = -1
          RotationWeight = 0.f
          TranslationSource = -1
          TranslationWeight = 0.f
          TailOffset = Vector3.Zero
          TailBone = -1
          Ik = None }

module Morph =
    let vertex name offsets =
        { Name = name
          Data = MorphData.Vertex offsets }

    let vertices morph =
        match morph.Data with
        | MorphData.Vertex offsets -> offsets
        | _ -> Array.empty

    let uvs morph =
        match morph.Data with
        | MorphData.Uv offsets -> offsets
        | _ -> Array.empty

    let bones morph =
        match morph.Data with
        | MorphData.Bone offsets -> offsets
        | _ -> Array.empty

    let groups morph =
        match morph.Data with
        | MorphData.Group offsets -> offsets
        | _ -> Array.empty

    let materials morph =
        match morph.Data with
        | MorphData.Material offsets -> offsets
        | _ -> Array.empty


module Model =
    // Picking stores material + 1 in one byte; zero identifies the background.
    let maximumMaterials = int Byte.MaxValue

    type private TextureSource =
        | TextureFile of path: string * width: int * height: int
        | DefaultToon of slot: int

    let private toonHeight = 256

    let private toonShadows =
        [| 210, 202, 204
           202, 204, 216
           211, 194, 184
           195, 197, 207
           191, 183, 201
           192, 178, 173
           173, 182, 195
           175, 169, 186
           167, 158, 155
           150, 153, 168 |]

    let private defaultToon slot =
        let red, green, blue = toonShadows[slot]
        let width = 0.8 - 0.075 * float slot
        let start = 0.54 - width * 0.5

        let pixels =
            Array.init toonHeight (fun row ->
                let position = float row / float (toonHeight - 1)
                let t = Math.Clamp((position - start) / width, 0.0, 1.0)
                let shade = t * t * (3.0 - 2.0 * t)

                let channel tint =
                    byte (Math.Round(255.0 + shade * float (tint - 255)))

                Rgba32(channel red, channel green, channel blue, 255uy))

        { Width = 1
          Height = toonHeight
          Pixels = pixels }

    let private findTexture (path: string) =
        if File.Exists path then
            Some path
        else
            let directory = Path.GetDirectoryName(path.AsSpan()).ToString()

            if Directory.Exists directory then
                let name = Path.GetFileName path

                match
                    Directory.EnumerateFiles directory
                    |> Seq.filter (fun candidate ->
                        String.Equals(Path.GetFileName candidate, name, StringComparison.OrdinalIgnoreCase))
                    |> Seq.truncate 2
                    |> Seq.toList
                with
                | [ candidate ] -> Some candidate
                | _ -> None
            else
                None

    let private finiteVec3 (v: Vector3) =
        Single.IsFinite v.X && Single.IsFinite v.Y && Single.IsFinite v.Z

    let private finiteVec4 (v: Vector4) =
        Single.IsFinite v.X
        && Single.IsFinite v.Y
        && Single.IsFinite v.Z
        && Single.IsFinite v.W

    let textureBudget (model: Model) =
        let budget = TextureBudget()

        for texture in model.Textures do
            budget.Reserve(int64 texture.Width * int64 texture.Height)

        budget

    let load (path: string) =
        let fileBytes =
            use input = File.OpenRead path

            if input.Length > 128L * 1024L * 1024L then
                invalidOp "PMX file exceeds 128 MiB."

            let buf = Array.zeroCreate<byte> (int input.Length)
            input.ReadExactly buf
            buf

        let sourceSha256 = Convert.ToHexString(SHA256.HashData fileBytes)
        use stream = new MemoryStream(fileBytes, false)
        use r = new BinaryReader(stream)

        let count limit =
            let n = r.ReadInt32()

            if n < 0 || n > limit then
                failwithf "Invalid PMX count: %d" n

            n

        let skip n =
            if n < 0 || stream.Position + int64 n > stream.Length then
                failwith "Truncated PMX data."

            stream.Position <- stream.Position + int64 n

        let v2 () = Vector2(r.ReadSingle(), r.ReadSingle())

        let v3 () =
            Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())

        let v4 () =
            Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle())

        if Encoding.ASCII.GetString(r.ReadBytes 4) <> "PMX " then
            failwith "Expected a PMX model."

        let version = r.ReadSingle()

        if version <> 2.0f then
            failwith "The avatar importer accepts PMX 2.0."

        let globals = r.ReadBytes(int (r.ReadByte()))

        if globals.Length <> 8 then
            failwith "Unsupported PMX header."

        let encoding = if globals[0] = 0uy then Encoding.Unicode else Encoding.UTF8

        let str () =
            let length = count 1048576
            let bytes = r.ReadBytes length

            if bytes.Length <> length then
                failwith "Truncated PMX string."

            encoding.GetString bytes

        let index slot unsigned =
            match globals[slot], unsigned with
            | 1uy, true -> int (r.ReadByte())
            | 1uy, false -> int (r.ReadSByte())
            | 2uy, true -> int (r.ReadUInt16())
            | 2uy, false -> int (r.ReadInt16())
            | 4uy, _ -> r.ReadInt32()
            | _ -> failwith "Unsupported PMX index size."

        let name = str ()
        str () |> ignore
        str () |> ignore
        str () |> ignore

        let unitWeights = [| 1.f |]
        let singleBoneCache = Collections.Generic.Dictionary<int, int array>(256)

        let singleBone b =
            match singleBoneCache.TryGetValue b with
            | true, existing -> existing
            | _ ->
                let arr = [| b |]
                singleBoneCache[b] <- arr
                arr

        let vertexSingle () =
            let value = r.ReadSingle()

            if not (Single.IsFinite value) then
                failwith "Non-finite PMX vertex attribute or skin weight."

            value

        let vertices =
            Array.init (count 1000000) (fun _ ->
                let position, normal, uv = v3 (), v3 (), v2 ()

                if
                    not (
                        finiteVec3 position
                        && finiteVec3 normal
                        && Single.IsFinite uv.X
                        && Single.IsFinite uv.Y
                    )
                then
                    failwith "Non-finite PMX vertex attribute."

                for _ in 1 .. 4 * int globals[1] do
                    vertexSingle () |> ignore

                let kind = r.ReadByte()
                let mutable sdef = None

                let bones, weights =
                    match kind with
                    | 0uy -> singleBone (index 5 false), unitWeights
                    | 1uy
                    | 3uy ->
                        let a, b = index 5 false, index 5 false
                        let weight = vertexSingle ()

                        if kind = 3uy then
                            let center, r0, r1 = v3 (), v3 (), v3 ()

                            if not (finiteVec3 center && finiteVec3 r0 && finiteVec3 r1) then
                                failwith "Non-finite SDEF input."

                            if weight < 0.f || weight > 1.f then
                                failwith "Invalid SDEF weight."

                            sdef <-
                                Some
                                    { Center = center
                                      Radius0 = r0
                                      Radius1 = r1 }

                        [| a; b |], [| weight; 1.f - weight |]
                    | 2uy ->
                        [| index 5 false; index 5 false; index 5 false; index 5 false |],
                        [| vertexSingle (); vertexSingle (); vertexSingle (); vertexSingle () |]
                    | _ -> failwithf "Unsupported skinning type %d" kind

                let edgeScale = Math.Clamp(vertexSingle (), 0.f, 4.f)

                { Position = position
                  Normal = normal
                  UV = uv
                  Bones = bones
                  Weights = weights
                  Sdef = sdef
                  EdgeScale = edgeScale })

        let mutable minY = Single.PositiveInfinity
        let mutable maxY = Single.NegativeInfinity

        for vertex in vertices do
            minY <- min minY vertex.Position.Y
            maxY <- max maxY vertex.Position.Y

        let height = maxY - minY

        if not (Single.IsFinite height) || height <= 0.f then
            failwith "PMX vertex bounds require a finite, positive height."

        let indexCount = count 4000000

        if indexCount % 3 <> 0 then
            failwith "Invalid PMX triangle indices."

        let indices = Array.zeroCreate<int> indexCount
        let vLen = vertices.Length

        for k in 0 .. indexCount - 1 do
            let idx = index 2 true

            if idx < 0 || idx >= vLen then
                failwith "Invalid PMX triangle indices."

            indices[k] <- idx

        let root =
            Path.GetFullPath(
                Path.GetDirectoryName path
                |> Option.ofObj
                |> Option.defaultWith (fun () -> failwith "Missing model directory.")
            )
            + Path.DirectorySeparatorChar.ToString()

        let texturePaths = Array.init (count 1024) (fun _ -> str ())
        let sharedToons = ResizeArray<int>()

        let textureIndex value =
            if value < -1 || value >= texturePaths.Length then
                failwith "Invalid PMX material texture index."

            value

        let color (v: Vector3) =
            if
                [| v.X; v.Y; v.Z |]
                |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f)
            then
                failwith "PMX material RGB must be finite and between zero and one."

            v

        let mutable first = 0

        let materialCount = r.ReadInt32()

        if materialCount < 1 || materialCount > maximumMaterials then
            failwithf "Avatar models require 1 to %d materials; found %d." maximumMaterials materialCount

        let materials =
            Array.init materialCount (fun _ ->
                let name = str ()
                str () |> ignore
                let diffuse = v4 ()
                let specular = color (v3 ())
                let shininess = r.ReadSingle()
                let ambient = color (v3 ())

                if not (Single.IsFinite shininess) || shininess < 0.f then
                    failwith "Invalid PMX specular exponent."

                let flags = r.ReadByte()
                let edgeColor = v4 ()
                let edgeSize = r.ReadSingle()
                let texture = textureIndex (index 3 false)
                let sphereTexture = textureIndex (index 3 false)
                let sphereMode = int (r.ReadByte())

                if sphereMode > 2 then
                    failwith
                        "Sphere subtexture mode requires additional UV support; this importer supports modes 0, 1, and 2."

                let toonTexture =
                    match r.ReadByte() with
                    | 0uy -> textureIndex (index 3 false)
                    | 1uy ->
                        let shared = int (r.ReadByte())

                        if shared > 9 then
                            failwith "Invalid PMX shared Toon index."

                        if not (sharedToons.Contains shared) then
                            sharedToons.Add shared

                        texturePaths.Length + sharedToons.IndexOf shared
                    | _ -> failwith "Invalid PMX shared Toon flag."

                str () |> ignore
                let n = count indices.Length

                if n % 3 <> 0 || n > indices.Length - first then
                    failwith "Invalid PMX material triangle range."

                let material =
                    { Name = name
                      Diffuse = diffuse
                      Texture = texture
                      Specular = specular
                      Shininess = shininess
                      Ambient = ambient
                      SphereTexture = sphereTexture
                      SphereMode = sphereMode
                      ToonTexture = toonTexture
                      First = first
                      Count = n
                      DoubleSided = flags &&& 1uy <> 0uy
                      EdgeEnabled = flags &&& 16uy <> 0uy
                      EdgeSize = edgeSize
                      EdgeColor = edgeColor }

                first <- first + n
                material)

        if first <> indices.Length then
            failwith "Material ranges do not cover the mesh."

        let bones =
            Array.init (count 10000) (fun _ ->
                let name = str ()
                str () |> ignore
                let position = v3 ()
                let parent = index 5 false
                let deformLayer = r.ReadInt32()
                let flags = int (r.ReadUInt16())

                let tailBone, tailOffset =
                    if flags &&& 1 <> 0 then
                        index 5 false, Vector3.Zero
                    else
                        let offset = v3 ()
                        -1, (if finiteVec3 offset then offset else Vector3.Zero)

                let source, weight =
                    if flags &&& 768 <> 0 then
                        let src = index 5 false
                        let w = r.ReadSingle()
                        src, (if Single.IsFinite w then Math.Clamp(w, -4.f, 4.f) else 0.f)
                    else
                        -1, 0.f

                if flags &&& 1024 <> 0 then
                    skip 12

                if flags &&& 2048 <> 0 then
                    skip 24

                if flags &&& 8192 <> 0 then
                    skip 4

                let ik =
                    if flags &&& 32 <> 0 then
                        let target = index 5 false
                        let loops = r.ReadInt32()
                        let limitAngle = r.ReadSingle()
                        let linkCount = count 1000

                        let links =
                            Array.init linkCount (fun _ ->
                                let linkBone = index 5 false
                                let hasLimits = r.ReadByte() <> 0uy

                                let validLimits, lo, hi =
                                    if hasLimits then
                                        let a, b = v3 (), v3 ()

                                        if finiteVec3 a && finiteVec3 b then
                                            true, Vector3.Min(a, b), Vector3.Max(a, b)
                                        else
                                            false, Vector3.Zero, Vector3.Zero
                                    else
                                        false, Vector3.Zero, Vector3.Zero

                                { Bone = linkBone
                                  HasLimits = validLimits
                                  MinimumAngle = lo
                                  MaximumAngle = hi })

                        if target >= 0 && loops > 0 && Single.IsFinite limitAngle && limitAngle > 0.f then
                            Some
                                { Target = target
                                  LoopCount = min 40 loops
                                  LimitAngle = Math.Clamp(limitAngle, 0.001f, MathF.PI)
                                  Links = links }
                        else
                            None
                    else
                        None

                { Name = name
                  Position = position
                  Parent = parent
                  DeformLayer = deformLayer
                  AfterPhysics = flags &&& 4096 <> 0
                  RotationSource = (if flags &&& 256 <> 0 then source else -1)
                  RotationWeight = (if flags &&& 256 <> 0 then weight else 0.f)
                  TranslationSource = (if flags &&& 512 <> 0 then source else -1)
                  TranslationWeight = (if flags &&& 512 <> 0 then weight else 0.f)
                  TailOffset = tailOffset
                  TailBone = tailBone
                  Ik = ik })

        let mutable remainingMorphEntries = 1000000

        let morphs =
            Array.init (count 10000) (fun _ ->
                let name = str ()
                str () |> ignore
                r.ReadByte() |> ignore
                let kind = r.ReadByte()
                let n = count remainingMorphEntries
                remainingMorphEntries <- remainingMorphEntries - n

                let data =
                    match kind with
                    | 0uy -> MorphData.Group(Array.zeroCreate n)
                    | 1uy -> MorphData.Vertex(Array.zeroCreate n)
                    | 2uy -> MorphData.Bone(Array.zeroCreate n)
                    | 3uy -> MorphData.Uv(Array.zeroCreate n)
                    | 4uy
                    | 5uy
                    | 6uy
                    | 7uy -> MorphData.AdditionalUv
                    | 8uy -> MorphData.Material(Array.zeroCreate n)
                    | _ -> failwithf "Unsupported morph type %d" kind

                let mutable entries = 0

                for _ in 1..n do
                    match data with
                    | MorphData.Group groupOffsets ->
                        let target = index 6 false
                        let factor = r.ReadSingle()

                        if target >= 0 && Single.IsFinite factor && factor <> 0.f then
                            groupOffsets[entries] <- target, Math.Clamp(factor, -4.f, 4.f)
                            entries <- entries + 1
                    | MorphData.Vertex offsets ->
                        let i = index 2 true
                        let delta = v3 ()

                        if i < 0 || i >= vertices.Length then
                            failwith "Invalid morph vertex."

                        offsets[entries] <- i, delta
                        entries <- entries + 1
                    | MorphData.Bone boneOffsets ->
                        let b = index 5 false
                        let translation = v3 ()
                        let rawQ = v4 ()

                        if b >= 0 && b < bones.Length && finiteVec3 translation && finiteVec4 rawQ then
                            let q = Quaternion(rawQ.X, rawQ.Y, rawQ.Z, rawQ.W)
                            let lenSq = q.LengthSquared()

                            let normQ =
                                if lenSq > 1e-8f then
                                    Quaternion.Normalize q
                                else
                                    Quaternion.Identity

                            boneOffsets[entries] <-
                                { Bone = b
                                  Translation = translation
                                  Rotation = normQ }

                            entries <- entries + 1
                    | MorphData.Uv uvOffsets ->
                        let i = index 2 true
                        let delta = v4 ()

                        if i < 0 || i >= vertices.Length then
                            failwith "Invalid UV morph vertex."

                        if
                            Single.IsFinite delta.X
                            && Single.IsFinite delta.Y
                            && (delta.X <> 0.f || delta.Y <> 0.f)
                        then
                            uvOffsets[entries] <- i, Vector2(delta.X, delta.Y)
                            entries <- entries + 1
                    | MorphData.AdditionalUv ->
                        index 2 true |> ignore
                        skip 16
                    | MorphData.Material materialOffsets ->
                        let targetMaterial = index 4 false
                        let op = r.ReadByte()
                        let diffuse = v4 ()
                        let specular = v3 ()
                        let shininess = r.ReadSingle()
                        let ambient = v3 ()
                        let edgeColor = v4 ()
                        let edgeSize = r.ReadSingle()
                        let textureTint = v4 ()
                        let _sphereTint = v4 ()
                        let _toonTint = v4 ()

                        if
                            targetMaterial >= -1
                            && targetMaterial < materials.Length
                            && (op = 0uy || op = 1uy)
                            && finiteVec4 diffuse
                            && finiteVec3 specular
                            && Single.IsFinite shininess
                            && finiteVec3 ambient
                            && finiteVec4 edgeColor
                            && Single.IsFinite edgeSize
                            && finiteVec4 textureTint
                        then
                            materialOffsets[entries] <-
                                { Material = targetMaterial
                                  IsAdditive = (op = 1uy)
                                  Diffuse = diffuse
                                  Specular = specular
                                  Shininess = shininess
                                  Ambient = ambient
                                  EdgeColor = edgeColor
                                  EdgeSize = edgeSize
                                  TextureTint = textureTint }

                            entries <- entries + 1

                { Name = name
                  Data =
                    match data with
                    | MorphData.Group offsets -> MorphData.Group offsets[.. entries - 1]
                    | MorphData.Vertex offsets -> MorphData.Vertex offsets
                    | MorphData.Bone offsets -> MorphData.Bone offsets[.. entries - 1]
                    | MorphData.Uv offsets -> MorphData.Uv offsets[.. entries - 1]
                    | MorphData.Material offsets -> MorphData.Material offsets[.. entries - 1]
                    | MorphData.AdditionalUv -> data })

        // Optional trailing PMX sections: DisplayFrames, RigidBodies, Joints.
        if stream.Position < stream.Length then
            let displayFrames = count 10000

            for _ in 1..displayFrames do
                str () |> ignore
                str () |> ignore
                r.ReadByte() |> ignore
                let elements = count 100000

                for _ in 1..elements do
                    match r.ReadByte() with
                    | 0uy -> index 5 false |> ignore
                    | 1uy -> index 6 false |> ignore
                    | kind -> failwithf "Unsupported PMX display element %d" kind

        let rigidBodies =
            if stream.Position < stream.Length then
                Array.init (count 10000) (fun _ ->
                    let bodyName = str ()
                    str () |> ignore
                    let bone = index 5 false
                    let group = r.ReadByte()
                    let mask = r.ReadUInt16()
                    let shape = r.ReadByte()
                    let size = v3 ()
                    let pos = v3 ()
                    let rot = v3 ()
                    let mass = r.ReadSingle()
                    let linDamp = r.ReadSingle()
                    let angDamp = r.ReadSingle()
                    let _restitution = r.ReadSingle()
                    let _friction = r.ReadSingle()
                    let mode = r.ReadByte()

                    { Name = bodyName
                      Bone = bone
                      Group = group
                      CollisionMask = mask
                      Shape = shape
                      Size = size
                      Position = pos
                      Rotation = rot
                      Mass = mass
                      LinearDamping = linDamp
                      AngularDamping = angDamp
                      Mode = mode })
            else
                [||]

        let joints =
            if stream.Position < stream.Length then
                Array.init (count 10000) (fun _ ->
                    let jointName = str ()
                    str () |> ignore
                    let kind = r.ReadByte()

                    if kind <> 0uy then
                        // PMX 2.0 defines only 6DOF spring joints; skip unknown extensions safely if bounded.
                        failwithf "Unsupported PMX joint kind %d" kind

                    let bodyA = index 7 false
                    let bodyB = index 7 false
                    let pos = v3 ()
                    let rot = v3 ()
                    let _transMin = v3 ()
                    let _transMax = v3 ()
                    let rotMin = v3 ()
                    let rotMax = v3 ()
                    let _springTrans = v3 ()
                    let springRot = v3 ()

                    { Name = jointName
                      BodyA = bodyA
                      BodyB = bodyB
                      Position = pos
                      Rotation = rot
                      RotationMin = rotMin
                      RotationMax = rotMax
                      SpringRotation = springRot })
            else
                [||]

        for i in 0 .. bones.Length - 1 do
            let mutable parent = bones[i].Parent
            let mutable steps = 0

            while parent <> -1 do
                if parent < 0 || parent >= bones.Length || steps >= bones.Length then
                    failwith "Invalid bone hierarchy."

                steps <- steps + 1
                parent <- bones[parent].Parent

        for v in vertices do
            for i in v.Bones do
                if i < 0 || i >= bones.Length then
                    failwith "Invalid skinning bone."

        let budget = TextureBudget()

        let localPaths =
            texturePaths
            |> Array.map (fun relative ->
                let path = Path.GetFullPath(Path.Combine(root, relative.Replace('\\', '/')))

                let within = Path.GetRelativePath(root, path)

                if
                    Path.IsPathRooted within
                    || within = ".."
                    || within.StartsWith(".." + Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                then
                    failwith "Texture escapes model directory."

                findTexture path
                |> Option.defaultWith (fun () -> failwithf "Missing or ambiguous texture: %s" relative))

        let uniquePathIndex =
            Collections.Generic.Dictionary<string, int>(localPaths.Length, StringComparer.Ordinal)

        let slotCount = localPaths.Length + sharedToons.Count
        let uniqueList = ResizeArray<TextureSource>(slotCount)
        let slotToUnique = Array.zeroCreate<int> slotCount

        for i = 0 to localPaths.Length - 1 do
            let p = localPaths[i]

            match uniquePathIndex.TryGetValue p with
            | true, uIdx -> slotToUnique[i] <- uIdx
            | _ ->
                let struct (w, h) = TextureImage.inspectAndReserve budget 8192 p
                let uIdx = uniqueList.Count
                uniquePathIndex[p] <- uIdx
                uniqueList.Add(TextureFile(p, w, h))
                slotToUnique[i] <- uIdx

        for i = 0 to sharedToons.Count - 1 do
            budget.Reserve(int64 toonHeight)
            slotToUnique[localPaths.Length + i] <- uniqueList.Count
            uniqueList.Add(DefaultToon sharedToons[i])

        let decode =
            function
            | TextureFile(path, width, height) -> TextureImage.decodeUnchecked width height path
            | DefaultToon slot -> defaultToon slot

        let decodedUnique = Array.zeroCreate<TextureImage> uniqueList.Count

        if uniqueList.Count = 1 then
            decodedUnique[0] <- decode uniqueList[0]
        elif uniqueList.Count > 1 then
            try
                Threading.Tasks.Parallel.For(
                    0,
                    uniqueList.Count,
                    fun uIdx -> decodedUnique[uIdx] <- decode uniqueList[uIdx]
                )
                |> ignore
            with :? AggregateException as agg ->
                Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(agg.Flatten().InnerExceptions[0]).Throw()

        let textures = ResizeArray<TextureImage>(decodedUnique)
        let opaqueIndices = Array.create decodedUnique.Length -1

        let sourceIndex slot =
            if slot < 0 then slot else slotToUnique[slot]

        let albedo = materials |> Array.map (fun m -> sourceIndex m.Texture) |> Set.ofArray

        let opaqueIndex slot =
            let source = sourceIndex slot

            if source < 0 then
                source
            else
                if opaqueIndices[source] < 0 then
                    let original = textures[source]

                    if original.Pixels |> Array.forall (fun pixel -> pixel.A = 255uy) then
                        opaqueIndices[source] <- source
                    else
                        let retainAlpha = albedo.Contains source

                        let pixels =
                            if retainAlpha then
                                budget.Reserve(int64 original.Pixels.Length)
                                Array.copy original.Pixels
                            else
                                original.Pixels

                        for i = 0 to pixels.Length - 1 do
                            let p = pixels[i]
                            pixels[i] <- Rgba32(p.R, p.G, p.B, 255uy)

                        if retainAlpha then
                            opaqueIndices[source] <- textures.Count
                            textures.Add { original with Pixels = pixels }
                        else
                            opaqueIndices[source] <- source

                opaqueIndices[source]

        let materials =
            materials
            |> Array.map (fun m ->
                { m with
                    Texture = sourceIndex m.Texture
                    ToonTexture = opaqueIndex m.ToonTexture
                    SphereTexture =
                        if m.SphereMode = 0 then
                            sourceIndex m.SphereTexture
                        else
                            opaqueIndex m.SphereTexture })

        { Name = name
          SourceSha256 = Some sourceSha256
          Vertices = vertices
          Indices = indices
          Textures = textures.ToArray()
          Materials = materials
          Bones = bones
          Morphs = morphs
          RigidBodies = rigidBodies
          Joints = joints
          Height = height }
