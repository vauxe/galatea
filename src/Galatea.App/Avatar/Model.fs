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
      Sdef: Sdef option }

type Texture =
    { Width: int
      Height: int
      Pixels: Rgba32 array }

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

type Bone =
    { Name: string
      Position: Vector3
      Parent: int
      RotationSource: int
      RotationWeight: float32 }

type Morph =
    { Name: string
      Offsets: (int * Vector3) array }

type Model =
    { Name: string
      SourceSha256: string option
      Vertices: Vertex array
      Indices: int array
      Textures: Texture array
      Materials: Material array
      Bones: Bone array
      Morphs: Morph array
      Height: float32 }

module Model =
    // Picking stores material + 1 in one byte; zero identifies the background.
    let maximumMaterials = int Byte.MaxValue

    let textureBudget (model: Model) =
        let budget = TextureBudget()

        for texture in model.Textures do
            budget.Reserve(int64 texture.Width * int64 texture.Height)

        budget

    let loadWithAssets (path: string) toons =
        use stream = File.OpenRead path

        if stream.Length > 128L * 1024L * 1024L then
            invalidOp "PMX file exceeds 128 MiB."

        let sourceSha256 = Convert.ToHexString(SHA256.HashData stream)
        stream.Position <- 0L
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

        let vertices =
            Array.init (count 500000) (fun _ ->
                let position, normal, uv = v3 (), v3 (), v2 ()
                skip (16 * int globals[1])
                let kind = r.ReadByte()
                let mutable sdef = None

                let bones, weights =
                    match kind with
                    | 0uy -> [| index 5 false |], [| 1.f |]
                    | 1uy
                    | 3uy ->
                        let a, b = index 5 false, index 5 false
                        let weight = r.ReadSingle()

                        if kind = 3uy then
                            let center, r0, r1 = v3 (), v3 (), v3 ()

                            for value in [ center.X; center.Y; center.Z; r0.X; r0.Y; r0.Z; r1.X; r1.Y; r1.Z; weight ] do
                                if not (Single.IsFinite value) then
                                    failwith "Non-finite SDEF input."

                            if weight < 0.f || weight > 1.f then
                                failwith "Invalid SDEF weight."

                            sdef <-
                                Some
                                    { Center = center
                                      Radius0 = r0
                                      Radius1 = r1 }

                        [| a; b |], [| weight; 1.f - weight |]
                    | 2uy -> Array.init 4 (fun _ -> index 5 false), Array.init 4 (fun _ -> r.ReadSingle())
                    | _ -> failwithf "Unsupported skinning type %d" kind

                r.ReadSingle() |> ignore

                { Position = position
                  Normal = normal
                  UV = uv
                  Bones = bones
                  Weights = weights
                  Sdef = sdef })

        let indices = Array.init (count 3000000) (fun _ -> index 2 true)

        if
            indices.Length % 3 <> 0
            || indices |> Array.exists (fun i -> i < 0 || i >= vertices.Length)
        then
            failwith "Invalid PMX triangle indices."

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
                skip 4
                let flags = int (r.ReadUInt16())

                if flags &&& 1 <> 0 then
                    index 5 false |> ignore
                else
                    skip 12

                let source, weight =
                    if flags &&& 768 <> 0 then
                        index 5 false, r.ReadSingle()
                    else
                        -1, 0.f

                if flags &&& 1024 <> 0 then
                    skip 12

                if flags &&& 2048 <> 0 then
                    skip 24

                if flags &&& 8192 <> 0 then
                    skip 4

                if flags &&& 32 <> 0 then
                    index 5 false |> ignore
                    skip 8
                    let links = count 1000

                    for _ in 1..links do
                        index 5 false |> ignore

                        if r.ReadByte() <> 0uy then
                            skip 24

                { Name = name
                  Position = position
                  Parent = parent
                  RotationSource = (if flags &&& 256 <> 0 then source else -1)
                  RotationWeight = weight })

        let mutable remainingMorphEntries = 1000000

        let morphs =
            Array.init (count 10000) (fun _ ->
                let name = str ()
                str () |> ignore
                r.ReadByte() |> ignore
                let kind = r.ReadByte()
                let n = count remainingMorphEntries
                remainingMorphEntries <- remainingMorphEntries - n
                let offsets = ResizeArray<int * Vector3>()

                for _ in 1..n do
                    match kind with
                    | 0uy ->
                        index 6 false |> ignore
                        skip 4
                    | 1uy ->
                        let i = index 2 true
                        let delta = v3 ()

                        if i < 0 || i >= vertices.Length then
                            failwith "Invalid morph vertex."

                        offsets.Add(i, delta)
                    | 2uy ->
                        index 5 false |> ignore
                        skip 28
                    | 3uy
                    | 4uy
                    | 5uy
                    | 6uy
                    | 7uy ->
                        index 2 true |> ignore
                        skip 16
                    | 8uy ->
                        index 4 false |> ignore
                        skip 113
                    | _ -> failwithf "Unsupported morph type %d" kind

                { Name = name
                  Offsets = offsets.ToArray() })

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

        let loadTexture (path: string) =
            let image = TextureImage.load budget 8192 path

            { Width = image.Width
              Height = image.Height
              Pixels = image.Pixels }

        let localTextures =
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

                let path =
                    if File.Exists path then
                        path
                    else
                        let directory =
                            Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue root

                        let matches =
                            Directory.GetFiles(directory)
                            |> Array.filter (fun p ->
                                String.Equals(
                                    Path.GetFileName p,
                                    Path.GetFileName path,
                                    StringComparison.OrdinalIgnoreCase
                                ))

                        if matches.Length <> 1 then
                            failwithf "Missing or ambiguous texture: %s" relative

                        matches[0]

                loadTexture path)

        let sharedTextures =
            sharedToons
            |> Seq.map (fun index ->
                let directory =
                    toons
                    |> Option.defaultWith (fun () ->
                        invalidOp "This model requires shared Toon textures; configure avatar.toons.")

                let path = Path.Combine(directory, sprintf "toon%02d.bmp" (index + 1))

                if not (File.Exists path) then
                    failwithf
                        "Missing shared Toon texture: %s. Configure avatar.toons with the MMD Data directory."
                        path

                loadTexture path)
            |> Seq.toArray
        // Color maps ignore alpha. Duplicate only textures also used as albedo,
        // so their transparent base-color coverage remains unchanged.
        let textures = ResizeArray<Texture>(Array.append localTextures sharedTextures)
        let baseTextures = materials |> Array.map (fun m -> m.Texture) |> Set.ofArray

        let colorMaps =
            materials
            |> Array.collect (fun m ->
                [| if m.ToonTexture >= 0 then
                       yield m.ToonTexture
                   if m.SphereTexture >= 0 && m.SphereMode <> 0 then
                       yield m.SphereTexture |])
            |> Array.distinct

        let replacements =
            colorMaps
            |> Array.map (fun i ->
                let original = textures[i]

                if original.Pixels |> Array.forall (fun p -> p.A = 255uy) then
                    i, i
                else
                    let duplicate = baseTextures.Contains i

                    if duplicate then
                        budget.Reserve(int64 original.Width * int64 original.Height)

                    let opaque =
                        { original with
                            Pixels = original.Pixels |> Array.map (fun p -> Rgba32(p.R, p.G, p.B, 255uy)) }

                    if duplicate then
                        let index = textures.Count
                        textures.Add opaque
                        i, index
                    else
                        textures[i] <- opaque
                        i, i)
            |> Map.ofArray

        let mapIndex i =
            replacements |> Map.tryFind i |> Option.defaultValue i

        let materials =
            materials
            |> Array.map (fun m ->
                { m with
                    ToonTexture = mapIndex m.ToonTexture
                    SphereTexture = mapIndex m.SphereTexture })

        { Name = name
          SourceSha256 = Some sourceSha256
          Vertices = vertices
          Indices = indices
          Textures = textures.ToArray()
          Materials = materials
          Bones = bones
          Morphs = morphs
          Height = (vertices |> Array.maxBy (fun v -> v.Position.Y) |> (fun v -> v.Position.Y)) }

    let load path = loadWithAssets path None
