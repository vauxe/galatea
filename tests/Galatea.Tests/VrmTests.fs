module Galatea.Tests.VrmTests

open System
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open Expecto
open Galatea.Avatar
open Galatea.Tests.EngineFixture

let private json =
    """
{
 "asset":{"version":"2.0"},"buffers":[{"byteLength":266}],
 "bufferViews":[
  {"buffer":0,"byteLength":36},{"buffer":0,"byteOffset":36,"byteLength":36},
  {"buffer":0,"byteOffset":72,"byteLength":24},{"buffer":0,"byteOffset":96,"byteLength":3},
  {"buffer":0,"byteOffset":100,"byteLength":2},{"buffer":0,"byteOffset":104,"byteLength":24},
  {"buffer":0,"byteOffset":128,"byteLength":64},{"buffer":0,"byteOffset":192,"byteLength":74}],
 "accessors":[
  {"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"},
  {"bufferView":1,"componentType":5126,"count":3,"type":"VEC3"},
  {"bufferView":2,"componentType":5126,"count":3,"type":"VEC2"},
  {"bufferView":3,"componentType":5121,"count":3,"type":"SCALAR"},
  {"componentType":5126,"count":3,"type":"VEC3","sparse":{"count":2,"indices":{"bufferView":4,"componentType":5121},"values":{"bufferView":5}}},
  {"bufferView":6,"componentType":5126,"count":1,"type":"MAT4"}],
 "images":[{"bufferView":7,"mimeType":"image/png"},{"bufferView":0,"mimeType":"image/png"}],
 "textures":[{"source":0},{"source":1}],
 "materials":[{"pbrMetallicRoughness":{"baseColorTexture":{"index":0,"extensions":{"KHR_texture_transform":{"scale":[0.5,1],"offset":[0.25,0]}}}}},{}],
 "nodes":[{"mesh":0,"translation":[1,0,0]},{"children":[2,3]},{"translation":[1,0,0]},{"children":[4]},{},{}],
 "skins":[{"joints":[1],"inverseBindMatrices":5}],
 "meshes":[{"extras":{"targetNames":["same","same","unused"]},"weights":[0,0.2,0],"primitives":[
  {"attributes":{"POSITION":0,"NORMAL":1,"TEXCOORD_0":2},"indices":3,"material":0,"targets":[{"POSITION":4},{"POSITION":4},{"POSITION":0}]},
  {"attributes":{"NORMAL":1,"POSITION":0,"TEXCOORD_0":2},"indices":3,"material":1,"targets":[{"POSITION":4},{"POSITION":4},{"POSITION":0}]}
 ]}],
 "extensions":{"VRM":{
  "meta":{"title":"fixture","texture":1},
  "materialProperties":[
    {"shader":"VRM/MToon","renderQueue":-1,"textureProperties":{"_MainTex":0,"_OutlineWidthTexture":0,"_ShadeTexture":0},
     "floatProperties":{"_BlendMode":3,"_CullMode":1,"_ShadeShift":0.2,"_ShadeToony":0.75,"_OutlineWidthMode":1,"_OutlineWidth":0.4,"_OutlineColorMode":1},
     "vectorProperties":{"_Color":[0.5,1,1,1],"_ShadeColor":[0.5,1,1,1]}},
    {"shader":"VRM/MToon","renderQueue":2012,"textureProperties":{"_MainTex":0,"_OutlineWidthTexture":0},
     "floatProperties":{"_BlendMode":0,"_OutlineWidthMode":2},"vectorProperties":{"_MainTex":[0.25,0,0.5,1]}}],
  "humanoid":{"humanBones":[{"bone":"head","node":1},{"bone":"leftEye","node":2}]},
  "firstPerson":{"lookAtTypeName":"BlendShape"},
  "blendShapeMaster":{"blendShapeGroups":[
    {"name":"happy","presetName":"joy","binds":[{"mesh":0,"index":0,"weight":40}]},
    {"name":"up","presetName":"lookup","binds":[{"mesh":0,"index":0,"weight":100}]}]},
  "secondaryAnimation":{
   "colliderGroups":[{"node":1,"colliders":[{"offset":{"x":1,"y":2,"z":3},"radius":0.2}]}],
   "boneGroups":[{"bones":[1,5],"center":0,"colliderGroups":[0],"stiffiness":0.23,"hitRadius":0.04,"gravityPower":0.3,"gravityDir":{"x":1,"y":0,"z":0}}]}
 }}
}
"""

let private fixture source =
    use stream = new MemoryStream()
    use writer = new BinaryWriter(stream)
    let jsonBytes = bytes source
    let size = (jsonBytes.Length + 3) / 4 * 4
    writer.Write "glTF"B
    writer.Write 2
    writer.Write(28 + size + 268)
    writer.Write size
    writer.Write "JSON"B
    writer.Write jsonBytes
    writer.Write(Array.create (size - jsonBytes.Length) 32uy)
    writer.Write 268
    writer.Write "BIN\000"B

    let floats (values: float32 list) =
        for x in values do
            writer.Write x

    floats [ 0.f; 0.f; 0.f; -1.f; 0.f; 0.f; 0.f; 2.f; 0.f ]
    floats [ 2.f; 0.f; 0.f; 0.f; 0.f; -1.f; 0.f; 0.f; -1.f ]
    floats [ 0.f; 0.f; 0.5f; 0.f; 1.f; 0.f ]

    writer.Write [| 0uy; 1uy; 2uy; 0uy; 0uy; 1uy; 0uy; 0uy |]

    for x in [ 1e-6f; 0.f; 0.f; 0.2f; 0.f; 0.f ] do
        writer.Write x

    for i = 0 to 15 do
        writer.Write(if i % 5 = 0 then 1.f else 0.f)
    // Two texels with unrelated red, green and alpha channels.
    writer.Write(
        Convert.FromBase64String
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEUlEQVR4nGNg+O/GsIDhxH8ADbUDrdW8zc4AAAAASUVORK5CYII="
    )

    writer.Write 0us
    stream.ToArray()

let private load (data: byte array) =
    use tmp = new TempDir()
    let path = tmp.Path "magic.pmx"
    File.WriteAllBytes(path, data)
    ModelLoader.load path

let private close actual expected =
    Expect.isLessThan (abs (actual - expected)) 1e-5f "float tolerance"

let private joint node =
    {
        Node = node
        HitRadius = 0.f
        Stiffness = 0.f
        GravityPower = 0.f
        GravityDir = -Vector3.UnitY
        Limit = SpringLimit.Free
        DragForce = 0.94f
    }

let private chain nodes =
    {
        Joints = Array.map joint nodes
        Center = None
        ColliderGroups = [||]
    }

let private springModel bones chains colliders =
    let m = load (fixture json)

    { m with
        Bones = bones
        Morphs = [||]
        Rig =
            { RigBindings.pmx bones [||] with
                Springs =
                    {
                        Chains = chains
                        ColliderGroups = colliders
                    }
            }
    }

let private rejectRig (model: Model) =
    Expect.isError (SecondaryMotion.tryLoad model "authored") "invalid rig refused at load time"
    let source = SecondaryMotion.Vrm model.Rig.Springs
    let order = Array.init model.Bones.Length id

    Expect.throwsT<ArgumentException>
        (fun () -> SecondaryMotion.Solver(model, source, order) |> ignore)
        "direct solver construction also validates the rig"

let private strap count =
    let bones =
        Array.init (count + 1) (fun i -> Bone.simple $"link{i}" (Vector3.UnitX * float32 i) (i - 1))

    let joints =
        Array.init bones.Length (fun i ->
            { joint i with
                Stiffness = 12.5f * 0.3f
                GravityPower = 12.5f
            })

    springModel
        bones
        [|
            {
                Joints = joints
                Center = None
                ColliderGroups = [||]
            }
        |]
        [||]

let private atTime (animator: Animator.Evaluator) t =
    animator.Evaluate { Scene.initial with Time = t }

let private snapshot animator t =
    let pose = atTime animator t
    MemoryMarshal.AsBytes(ReadOnlySpan<Matrix4x4>(pose.Matrices)).ToArray()

let private position (model: Model) (pose: Pose) node =
    Vector3.Transform(model.Bones[node].Position, pose.Matrices[node])

let private firstStep model =
    let animator = StageRenderer.createAnimator model (Some "authored")
    atTime animator 0. |> ignore
    atTime animator (1. / 60.)

let private surface policy queue compositing =
    match policy with
    | AlphaPolicy.Inferred -> MaterialSurface.PmxInferred
    | AlphaPolicy.Opaque
    | AlphaPolicy.Mask _
    | AlphaPolicy.Blend
    | AlphaPolicy.BlendWithDepth ->
        MaterialSurface.AuthoredMToon
            {
                AlphaPolicy = policy
                RenderQueue = queue
                CullMode = CullMode.Back
                ShadeColor = Vector3.Zero
                ShadeShift = 0.f
                ShadeToony = 0.9f
                UvTransform = MToon.identityUv
                ShadeTexture = -1
                MatcapFactor = Vector3.Zero
                Outline = OutlineMode.None
                OutlineLightingMixFactor = 0.f
                AuthoredCompositing = compositing
            }

let private ramp (shade: string) (shift: float32) (toony: float32) =
    let source =
        json
            .Replace(
                """"_BlendMode":3,"_CullMode":1,"_ShadeShift":0.2,"_ShadeToony":0.75""",
                FormattableString.Invariant(
                    $""""_BlendMode":0,"_CullMode":2,"_ShadeShift":{shift},"_ShadeToony":{toony}"""
                )
            )
            .Replace(""""_ShadeColor":[0.5,1,1,1]""", $""""_ShadeColor":[{shade},1]""")

    (load (fixture source)).Materials[0].Surface

let private renderWith normal (authoredBlend: float32 option) shadow hairShadow build =
    let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

    if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
        skiptest "Build avatar-native for VRM GPU fixtures."

    use tmp = new TempDir()
    let model = load (fixture json)

    let state =
        { Scene.initial with
            Composition = Composition.Close
            BackdropColor = 0u
        }

    let w, h = 256, 128
    let _, distance = Camera.targetAndDistance Vector3.Zero 10.f [||] state w h 1.f
    let vertices = ResizeArray<Vertex>()
    let parts = ResizeArray<Material>()
    let settings = ResizeArray<string>()

    let blend =
        match authoredBlend with
        | None -> ""
        | Some value -> FormattableString.Invariant($""","authoredBlend":{value}""")

    let quad x y halfX halfY z color texture mode role =
        let start = vertices.Count

        let units =
            2.f * (distance + z) / (float32 h * Camera.projectionY state.Composition)

        for dx, dy in
            [
                -halfX, -halfY
                -halfX, halfY
                halfX, halfY
                -halfX, -halfY
                halfX, halfY
                halfX, -halfY
            ] do
            vertices.Add
                { model.Vertices[0] with
                    Position = Vector3((x + dx - 128.f) * units, (64.f - y + dy) * units, z)
                    Normal = normal
                    UV = Vector2(0.5f)
                    EdgeScale = 0.f
                }

        let i = parts.Count

        parts.Add
            { model.Materials[0] with
                Name = string i
                First = start
                Count = 6
                Diffuse = color
                Texture = texture
                Surface = mode
                DoubleSided = false
                EdgeEnabled = false
            }

        settings.Add $"""{{"index":{i},"name":"{i}","role":"{role}"{blend}}}"""

    build quad

    let m =
        { model with
            Vertices = vertices.ToArray()
            Indices = Array.init vertices.Count id
            Materials = parts.ToArray()
            Rig = RigBindings.pmx model.Bones [||]
            Morphs = [||]
            Height = 10.f
            Textures =
                [|
                    {
                        Width = 1
                        Height = 1
                        Rgba = [| 255uy; 255uy; 255uy; 0uy |]
                    }
                |]
        }

    let entries = String.concat "," settings
    let digest = m.SourceSha256.Value

    let profile =
        tmp.Write
            "studio.json"
            $"""{{
      "model":"fixture","modelSha256":"{digest}",
      "lighting":{{"direction":[1,0,-1],"key":1,"fill":0.1,"rim":0,"shadow":{shadow},"exposure":1,"hairShadow":{hairShadow}}},
      "materials":[{entries}]
    }}"""

    use renderer = new StageRenderer.Renderer(m, materialProfile = profile)
    Expect.equal m.Textures[0].Rgba[3] 0uy "GPU preparation preserves the caller's texture"
    use frame = renderer.RenderPixels(state, w, h)
    let pixels = frame.Words.ToArray()
    let sample x y = pixels[2 * (y * w + x)]
    sample

let private render = renderWith (-Vector3.UnitZ) None

let private redChannel word = int (word &&& 255u)
let private greenChannel word = int ((word >>> 8) &&& 255u)
let private blueChannel word = int ((word >>> 16) &&& 255u)
let private materialId word = int (word >>> 24)

// Reuse the binary layout of the legacy fixture, including sparse deltas.
let private modern =
    json.Substring(0, json.IndexOf(" \"materials\"", StringComparison.Ordinal))
    + """
    "materials":[{}],
    "nodes":[{"mesh":0}],
    "meshes":[{"primitives":[{"attributes":{"POSITION":0,"NORMAL":1,"TEXCOORD_0":2},"indices":3,"targets":[{"POSITION":4}]}]}],
    "extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"Modern"}}}
    }
    """

let private modernBytes source =
    let data = fixture source
    let offset = data.Length - 268

    let set i (x: float32) =
        BitConverter.GetBytes(x).CopyTo(data, offset + i * 4)
    // An asymmetric +Z facing triangle and authored outward normals.
    set 3 1.f

    for i = 0 to 2 do
        set (3 * i + 2) 0.4f
        set (3 * i + 9) 0.f
        set (3 * i + 11) 1.f

    data

let private modernModel source = load (modernBytes source)

let private withNodes (nodes: string) (source: string) =
    source.Replace("""[{"mesh":0}]""", "[" + nodes + "]")

let private withRig (rig: string) (source: string) =
    source.Replace(""""meta":""", rig + ""","meta":""")

let private withSkin (source: string) =
    // Zero-filled JOINTS, normalized weights interleaved in the normal view.
    source
        .Replace(""""byteOffset":36""", """"byteOffset":36,"byteStride":12""")
        .Replace(
            """"MAT4"}]""",
            """"MAT4"},{"componentType":5121,"count":3,"type":"VEC4"},{"bufferView":1,"byteOffset":8,"componentType":5121,"normalized":true,"count":3,"type":"VEC4"}]"""
        )
        .Replace(""""NORMAL":1""", """"NORMAL":1,"JOINTS_0":6,"WEIGHTS_0":7""")
        .Replace(
            """"meshes":""",
            """"skins":[{"joints":[2],"inverseBindMatrices":5},{"joints":[2]},{"joints":[2],"inverseBindMatrices":5}],"meshes":"""
        )

let private affine (model: Model) =
    match model.BindLayout with
    | BindLayout.Affine bind -> bind
    | BindLayout.TranslationOnly -> failtest "expected an affine bind"

let private nearby (a: Vector3) b =
    Expect.isLessThan (Vector3.Distance(a, b)) 0.0001f $"expected {b}, got {a}"

let private toon (m: Material) =
    match m.Surface with
    | MaterialSurface.AuthoredMToon t -> t
    | MaterialSurface.PmxInferred -> failtest "missing glTF material"

let private vertexAt (model: Model) (pose: Pose) i =
    let v = model.Vertices[i]
    Skinning.Evaluator(pose.Matrices).Position(v, v.Position)

let private requireGpu () =
    let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

    if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
        skiptest "Build avatar-native for VRM GPU fixtures."

let private pixelsOf (model: Model) =
    requireGpu ()
    use renderer = new StageRenderer.Renderer(model)

    use frame =
        renderer.RenderPixels(
            { Scene.fullView Scene.initial with
                BackdropColor = 0u
            },
            128,
            128
        )

    let words = frame.Words.ToArray()
    Array.init (128 * 128) (fun i -> words[i * 2])

let private clip bone translation rotation : Vmd.Clip =
    {
        ModelName = ""
        MaxFrame = 0
        BoneTracks =
            [|
                {
                    Bone = bone
                    Keys =
                        [|
                            {
                                Frame = 0
                                Translation = translation
                                Rotation = rotation
                                CurveLo = 0UL
                                CurveHi = 0UL
                            }
                        |]
                }
            |]
        MorphTracks = [||]
    }

let private expressionPose (model: Model) tracks =
    let motion =
        { clip 0 Vector3.Zero Quaternion.Identity with
            BoneTracks = [||]
            MorphTracks =
                tracks
                |> Array.map (fun (index, weight) ->
                    {
                        Morph = index
                        Keys = [| { Frame = 0; Weight = weight } |]
                    })
        }

    Animator.Evaluator(model, vmd = motion).Evaluate
        { Scene.initial with
            Gaze = Vector2.One
        }

let private withSpring (spring: string) (source: string) =
    source.Replace(""""VRMC_vrm":""", """"VRMC_springBone":{""" + spring + """},"VRMC_vrm":""")

let private withMaterial (material: string) (source: string) =
    source.Replace(""""materials":[{}]""", """"materials":[{""" + material + """}]""")

let private expressionFrames (m: Model) =
    requireGpu ()
    use renderer = new GpuRaster.Renderer(m)

    let render w =
        let pose = expressionPose m [| m.Rig.Expressions.Happy, w |]
        renderer.Reset()

        use frame =
            renderer.RenderPixels(
                { Scene.fullView Scene.initial with
                    BackdropColor = 0u
                },
                (fun () -> pose),
                128,
                128
            )

        let data = frame.Words.ToArray()

        Array.init (128 * 128) (fun i ->
            let word = data[2 * i]

            if materialId word = 0 && data[2 * i + 1] <> 0u then
                failtest "background acquired picking height"

            word)

    let before = render 0.f
    let after = render 1.f
    Expect.sequenceEqual (render 0.f) before "deactivation restores original material"
    before, after

let private average channel (pixels: uint32 array) =
    let surface = pixels |> Array.filter (fun w -> materialId w > 0)
    Expect.isGreaterThan surface.Length 1000 "covered triangle"
    surface |> Array.averageBy (channel >> float)

let private modernTests =
    testList
        "1.0"
        [
            test "reject reflected inverse binds and unimplemented required extensions" {
                let data =
                    modern |> withSkin |> withNodes """{"mesh":0,"skin":0},{},{}""" |> modernBytes

                BitConverter.GetBytes(-1.f).CopyTo(data, data.Length - 268 + 128)
                Expect.throwsT<InvalidDataException> (fun () -> load data |> ignore) "negative determinant"

                let source =
                    modern.Replace(""""asset":""", """"extensionsUsed":["KHR_materials_emissive_strength"],"asset":""")

                modernModel source |> ignore

                Expect.throwsT<InvalidDataException>
                    (fun () -> modernModel (source.Replace("extensionsUsed", "extensionsRequired")) |> ignore)
                    "unsupported requirement"
            }
            test "quantized unnormalized positions, UVs and sparse signed morphs decode numerically" {
                let data =
                    modern
                        .Replace(""""asset":""", """"extensionsRequired":["KHR_mesh_quantization"],"asset":""")
                        .Replace(""""bufferView":0,"componentType":5126""", """"bufferView":0,"componentType":5120""")
                        .Replace(""""bufferView":2,"componentType":5126""", """"bufferView":2,"componentType":5123""")
                        .Replace("""{"componentType":5126,"count":3""", """{"componentType":5122,"count":3""")
                        .Replace(""""primitives":""", """"weights":[1],"primitives":""")
                    |> modernBytes

                let start = data.Length - 268
                Array.Clear(data, start, 36)
                data[start + 3] <- 255uy
                data[start + 7] <- 2uy
                BitConverter.GetBytes(501us).CopyTo(data, start + 72)
                Array.Clear(data, start + 104, 24)
                BitConverter.GetBytes(-2s).CopyTo(data, start + 110)
                let model = load data
                nearby model.Vertices[1].Position (Vector3(-12.5f, 0.f, 0.f))
                close model.Height 25.f
                close model.Vertices[0].UV.X 501.f
                Expect.equal (Morph.vertices model.Morphs[0]) [| struct (1, Vector3(-25.f, 0.f, 0.f)) |] "signed short"
            }
            test "affine spring drivers retain animated passive descendants and world-space VMD displacement" {
                let model =
                    modern
                    |> withNodes
                        """{"rotation":[0,0,0.70710678,0.70710678],"scale":[2,2,2],"children":[1]},{"translation":[1,0,0],"mesh":0}"""
                    |> withSpring """"springs":[{"joints":[{"node":0},{"node":1}]}]"""
                    |> modernModel

                let shift = Vector3(1.f, 2.f, 3.f)
                let motion = clip 1 shift (Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f))
                let primary = Animator.Evaluator(model, vmd = motion).Evaluate Scene.initial
                nearby primary.Matrices[0].Translation (model.Bones[1].Position + shift)

                let animator =
                    Animator.Evaluator(model, vmd = motion, motion = SecondaryMotion.Vrm model.Rig.Springs)

                for t in [ 0.; 1. / 60. ] do
                    let pose = atTime animator t
                    nearby pose.Matrices[0].Translation primary.Matrices[0].Translation
                    nearby (vertexAt model pose 1) (vertexAt model primary 1)
            }
            test "spring limits validate at the solver boundary and absent angles default to zero" {
                for limit in
                    [
                        SpringLimit.Cone(-1.f, Quaternion.Identity)
                        SpringLimit.Hinge(Single.NaN, Quaternion.Identity)
                        SpringLimit.Spherical(0.f, Single.PositiveInfinity, Quaternion.Identity)
                        SpringLimit.Cone(MathF.BitIncrement MathF.PI, Quaternion.Identity)
                        SpringLimit.Hinge(MathF.BitIncrement MathF.PI, Quaternion.Identity)
                        SpringLimit.Spherical(MathF.BitIncrement MathF.PI, 0.f, Quaternion.Identity)
                        SpringLimit.Spherical(0.f, MathF.BitIncrement(MathF.PI / 2.f), Quaternion.Identity)
                        SpringLimit.Cone(0.f, Quaternion.Zero)
                        SpringLimit.Hinge(0.f, Quaternion(Vector3.UnitY, Single.NaN))
                        SpringLimit.Spherical(0.f, 0.f, Quaternion(Vector3.UnitY, 1.f))
                    ] do
                    let model = strap 1
                    let joints = model.Rig.Springs.Chains[0].Joints
                    joints[0] <- { joints[0] with Limit = limit }
                    rejectRig model

                let source =
                    modern
                    |> withNodes """{"mesh":0,"children":[1]},{"translation":[1,0,0]},{}"""
                    |> withSpring
                        """"colliders":[{"node":2,"shape":{"sphere":{}}}],"springs":[{"center":2,"joints":[{"node":0,"extensions":{"VRMC_springBone_limit":{"limit":{"cone":{}}}}},{"node":1}]}]"""

                let first = (modernModel source).Rig.Springs.Chains[0].Joints[0]
                close first.DragForce 0.5f
                Expect.equal first.Limit (SpringLimit.Cone(0.f, Quaternion.Identity)) "omitted angle"

                for invalid in
                    [
                        source.Replace(""""cone":{}""", """"cone":{"angle":-0.1}""")
                        source.Replace(""""sphere":{}""", """"plane":{}""")
                        source.Replace(""""sphere":{}""", """"sphere":{"inside":true}""")
                        source.Replace(""""translation":[1,0,0]""", """"scale":[1,-1,1]""")
                        source.Replace(""",{}]""", """,{"scale":[1,1,-1]}]""").Replace(""""center":2,""", "")
                        source.Replace(""",{}]""", """,{"scale":[1,1,-1]}]""").Replace(""""node":2""", """"node":1""")
                    ] do
                    Expect.throwsT<InvalidDataException> (fun () -> modernModel invalid |> ignore) "invalid spring"
            }
            test "spring limit rotation is relative to the aligned +X segment in the posed hierarchy" {
                let model =
                    modern
                    |> withNodes
                        """
                        {"children":[1],"rotation":[0,-0.70710678,0,0.70710678]},
                        {"children":[2],"rotation":[-0.70710678,0,0,0.70710678]},
                        {"translation":[1,0,0],"mesh":0}
                        """
                    |> withSpring
                        """
                        "springs":[{"joints":[{"node":1,"extensions":{"VRMC_springBone_limit":{
                            "limit":{"cone":{"angle":0,"rotation":[-0.25881905,0,0,0.96592583]}}
                        }}},{"node":2}]}]
                        """
                    |> modernModel

                // In renderer coordinates the cone rotates +Y by 30 degrees about X.
                // Aligning to +X gives (cos 30, 0, sin 30), then local X90 and parent Y90.
                let tip = (firstStep model).Matrices[0].Translation
                nearby tip (12.5f * Vector3(0.f, -0.5f, -sqrt 0.75f))
            }
            test "copy rotation composes noncommuting rest frames in dependency order" {
                let model =
                    modern
                    |> withNodes
                        """
                    {"mesh":0,"rotation":[0,-0.70710678,0,0.70710678],"extensions":{"VRMC_node_constraint":{"constraint":{"rotation":{"source":1}}}}},
                    {"extensions":{"VRMC_node_constraint":{"constraint":{"rotation":{"source":2,"weight":0.5}}}}},
                    {"rotation":[0,0,0.70710678,0.70710678]}"""
                    |> modernModel

                let q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.8f)

                let pose =
                    Animator.Evaluator(model, vmd = clip 2 Vector3.Zero q).Evaluate Scene.initial
                // Relative to source rest (+90 Z), world +Y is local +X.
                let expected = Matrix4x4.CreateRotationX(0.4f) * (affine model).RestLocal[0]

                for v in [ Vector3.UnitX; Vector3.UnitY; Vector3.UnitZ ] do
                    nearby (Vector3.TransformNormal(v, pose.Matrices[0])) (Vector3.TransformNormal(v, expected))
            }
            test "roll isolates twist on all three axes after Z reflection" {
                for key, axis, other, sign in
                    [
                        "X", Vector3.UnitX, Vector3.UnitY, -1.f
                        "Y", Vector3.UnitY, Vector3.UnitZ, -1.f
                        "Z", Vector3.UnitZ, Vector3.UnitX, 1.f
                    ] do
                    let model =
                        modern
                        |> withNodes (
                            """{"mesh":0,"extensions":{"VRMC_node_constraint":{"constraint":{"roll":{"source":1,"rollAxis":"AXIS","weight":0.5}}}}},{}"""
                                .Replace("AXIS", key)
                        )
                        |> modernModel

                    let twist = Quaternion.CreateFromAxisAngle(axis, sign * 0.7f)
                    let swing = Quaternion.CreateFromAxisAngle(other, 0.6f)

                    let pose =
                        Animator.Evaluator(model, vmd = clip 1 Vector3.Zero (swing * twist)).Evaluate Scene.initial

                    nearby (Vector3.TransformNormal(axis, pose.Matrices[0])) axis

                    nearby
                        (Vector3.TransformNormal(other, pose.Matrices[0]))
                        (Vector3.Transform(other, Quaternion.CreateFromAxisAngle(axis, sign * 0.35f)))
            }
            test "roll converts a rotated source to the reflected destination rest frame" {
                let model =
                    modern
                    |> withNodes
                        """
                      {"mesh":0,"rotation":[0,0.70710678,0,0.70710678],
                       "extensions":{"VRMC_node_constraint":{"constraint":{"roll":{"source":1,"rollAxis":"X"}}}}},
                      {"rotation":[0.70710678,0,0,0.70710678]}"""
                    |> modernModel
                // Reflected -90 Y maps local X to +Z. A world Z twist must
                // rotate local Y to world -X regardless of source rest pose.
                let q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2.f)

                let pose =
                    Animator.Evaluator(model, vmd = clip 1 Vector3.Zero q).Evaluate Scene.initial

                nearby (Vector3.TransformNormal(Vector3.UnitX, pose.Matrices[0])) Vector3.UnitZ
                nearby (Vector3.TransformNormal(Vector3.UnitY, pose.Matrices[0])) (-Vector3.UnitX)
            }
            test "aim uses the updated source subtree and mirrored rest axis in a rotated parent" {
                for key, axis in
                    [
                        "PositiveZ", -Vector3.UnitZ
                        "NegativeZ", Vector3.UnitZ
                        "PositiveX", Vector3.UnitX
                        "NegativeX", -Vector3.UnitX
                        "PositiveY", Vector3.UnitY
                        "NegativeY", -Vector3.UnitY
                    ] do
                    let model =
                        modern
                        |> withNodes (
                            """
                          {"mesh":0,"extensions":{"VRMC_node_constraint":{"constraint":{"aim":{"source":2,"aimAxis":"AXIS"}}}}},
                          {"children":[0],"rotation":[0,0,0.70710678,0.70710678]},
                          {"translation":[1,0,0]},
                          {"children":[2],"extensions":{"VRMC_node_constraint":{"constraint":{"rotation":{"source":4}}}}},
                          {}"""
                                .Replace("AXIS", key)
                        )
                        |> modernModel

                    let q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2.f)

                    let pose =
                        Animator.Evaluator(model, vmd = clip 4 Vector3.Zero q).Evaluate Scene.initial

                    nearby (Vector3.TransformNormal(axis, pose.Matrices[0])) Vector3.UnitY
            }
            test "constraints ignore metadata and null siblings and reject reflected destinations and aim sources" {
                let constraintNode =
                    """{"mesh":0,"extensions":{"VRMC_node_constraint":{"constraint":{"rotation":{"source":1},"roll":null,"aim":null,"extras":{},"extensions":{}}}}}"""

                let model = modern |> withNodes (constraintNode + ",{}") |> modernModel
                let q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f)

                let pose =
                    Animator.Evaluator(model, vmd = clip 1 Vector3.Zero q).Evaluate Scene.initial

                nearby (Vector3.TransformNormal(Vector3.UnitX, pose.Matrices[0])) (Vector3.Transform(Vector3.UnitX, q))

                for nodes in
                    [
                        constraintNode + """,{},{"scale":[-1,1,1],"children":[0]}"""
                        """{"mesh":0,"extensions":{"VRMC_node_constraint":{"constraint":{"aim":{"source":1,"aimAxis":"PositiveX"}}}}},{"scale":[1,-1,1]}"""
                    ] do
                    Expect.throwsT<InvalidDataException>
                        (fun () -> modern |> withNodes nodes |> modernModel |> ignore)
                        "negative scale"
            }
            test "constraint cycles, invalid references, axes, weights and ambiguous kinds are rejected" {
                let node item =
                    """{"mesh":0,"extensions":{"VRMC_node_constraint":{"constraint":{"""
                    + item
                    + """}}}}"""

                let copy = node """"rotation":{"source":1}"""

                for nodes in
                    [
                        copy + "," + node """"rotation":{"source":0}"""
                        node """"rotation":{"source":0}"""
                        copy
                        node """"rotation":null,"extras":{}""" + ",{}"
                        node """"rotation":{"source":1,"weight":1.01}""" + ",{}"
                        node """"aim":{"source":1,"aimAxis":"Z"}""" + ",{}"
                        node """"rotation":{"source":1},"roll":{"source":1,"rollAxis":"Y"}""" + ",{}"
                        (node """"aim":{"source":1,"aimAxis":"PositiveX"}""")
                            .Replace(""""mesh":0""", """"mesh":0,"children":[1]""")
                        + ",{}"
                    ] do
                    Expect.throwsT<InvalidDataException>
                        (fun () -> modern |> withNodes nodes |> modernModel |> ignore)
                        "invalid constraint"
            }
            test "binary sources require more than half weight and any override suppresses binary targets" {
                let evaluate options blinkBinary w =
                    let source =
                        """"expressions":{"preset":{"happy":{OPTIONS},"blink":{"isBinary":BINARY,"morphTargetBinds":[{"node":0,"index":0,"weight":0.8}]}}}"""
                            .Replace("OPTIONS", options)
                            .Replace("BINARY", blinkBinary)

                    let m = modern |> withRig source |> modernModel
                    let e = m.Rig.Expressions
                    let pose = expressionPose m [| e.Happy, w; e.Blink, 1.f |]
                    close pose.MorphWeights[0] (pose.MorphWeights[e.Blink] * 0.8f)
                    pose.MorphWeights[e.Blink]

                close (evaluate "\"overrideBlink\":\"block\"" "false" 0.01f) 0.f
                close (evaluate "\"overrideBlink\":\"blend\"" "false" 0.25f) 0.75f

                for mode in [ "block"; "blend" ] do
                    let binary = $""""isBinary":true,"overrideBlink":"{mode}" """
                    close (evaluate binary "false" 0.5f) 1.f
                    close (evaluate binary "false" 0.501f) 0.f

                close (evaluate "\"overrideBlink\":\"blend\"" "true" 0.f) 1.f
                close (evaluate "\"overrideBlink\":\"blend\"" "true" 0.2f) 0.f

                let legacy =
                    json.Replace("\"presetName\":\"joy\"", """"presetName":"joy","isBinary":true""")
                    |> fixture
                    |> load

                close
                    (expressionPose legacy [| legacy.Rig.Expressions.Happy, 0.5f; legacy.Rig.Expressions.LookUp, 0.f |])
                        .MorphWeights[0]
                    0.f
            }
            test "blink, gaze and mouth presets cannot override their own category" {
                let m =
                    modern
                    |> withRig
                        """
                        "expressions":{"preset":{
                            "blink":{"overrideBlink":"block"},"blinkRight":{},
                            "lookDown":{"overrideLookAt":"blend"},"lookLeft":{},
                            "ih":{"overrideMouth":"block"},"oh":{}
                        }}
                        """
                    |> modernModel

                let e = m.Rig.Expressions

                let tracks =
                    [|
                        e.Blink, 1.f
                        e.BlinkRight, 0.6f
                        e.LookDown, 0.7f
                        e.LookLeft, 0.8f
                        e.MouthI, 0.3f
                        e.MouthO, 0.4f
                    |]

                let pose = expressionPose m tracks

                for i, w in tracks do
                    close pose.MorphWeights[i] w
            }
            test "look defaults, stacked mouth overrides and both procedural gaze paths" {
                let source =
                    modern
                    |> withRig
                        """
                    "humanoid":{"humanBones":{"leftEye":{"node":0}}},
                    "lookAt":{"type":"expression","rangeMapVerticalUp":{"inputMaxValue":5}},
                    "expressions":{"preset":{"aa":{},"lookUp":{},"happy":{"overrideLookAt":"block","overrideMouth":"blend"},"sad":{"overrideMouth":"blend"}}}
                    """

                for mode, scale in [ "expression", 1.f; "bone", 10.f ] do
                    let m = modernModel (source.Replace("expression\"", mode + "\""))
                    close m.Rig.Ranges.VerticalUp.Value.OutputScale scale
                    let e = m.Rig.Expressions
                    let pose = expressionPose m [| e.Happy, 0.3f; e.Sad, 0.2f; e.MouthA, 0.8f |]
                    close pose.MorphWeights[e.MouthA] 0.4f
                    close pose.MorphWeights[e.LookUp] 0.f
                    Expect.equal pose.Matrices[0] Matrix4x4.Identity "eye motion blocked"
                    let active = expressionPose m [||]

                    if mode = "expression" then
                        close active.MorphWeights[e.LookUp] 1.f
                    else
                        Expect.notEqual active.Matrices[0] Matrix4x4.Identity "eye motion active"
            }
            test "expression metadata rejects invalid overrides, material references and vector lengths" {
                for fields in
                    [
                        """"overrideMouth":"other" """
                        """"textureTransformBinds":[{"material":1}]"""
                        """"materialColorBinds":[{"material":-1,"type":"color","targetValue":[1,0,0,1]}]"""
                        """"materialColorBinds":[{"material":0,"type":"shadeColor","targetValue":[0,0,0]}]"""
                    ] do
                    let source =
                        modern |> withRig (""""expressions":{"custom":{"test":{""" + fields + "}}}")

                    Expect.throwsT<InvalidDataException> (fun () -> modernModel source |> ignore) "invalid expression"
            }
            test "disabled outlines and zero-gain matcaps do not decode unused textures" {
                let m =
                    modern
                    |> withMaterial
                        """"extensions":{"VRMC_materials_mtoon":{"outlineWidthMultiplyTexture":{"index":1},"matcapTexture":{"index":1},"matcapFactor":[0,0,0]}}"""
                    |> modernModel

                Expect.isEmpty m.Textures "invalid source not decoded"
                Expect.equal m.Materials[0].SphereTexture -1 "no sphere"
            }
            test "plain glTF materials keep the linear base albedo in shade" {
                let m =
                    modern
                    |> withMaterial
                        """"pbrMetallicRoughness":{"baseColorTexture":{"index":0},"baseColorFactor":[0.25,0.5,0,1]}"""
                    |> modernModel

                let material = m.Materials[0]
                Expect.equal (toon material).ShadeTexture material.Texture "albedo map"
                nearby (toon material).ShadeColor (Vector3(0.25f, 0.5f, 0.f))
            }
            testSequenced
            <| test "GPU color and shade binds replace linear factors even when the starting channel is zero" {
                let m =
                    modern
                    |> withMaterial
                        """
                    "pbrMetallicRoughness":{"baseColorFactor":[1,0,0,1]},
                    "extensions":{"VRMC_materials_mtoon":{"shadeColorFactor":[0,0,0]}}
                    """
                    |> withRig
                        """
                    "expressions":{"preset":{"happy":{"materialColorBinds":[
                        {"material":0,"type":"color","targetValue":[0,0.5,0,1]},
                        {"material":0,"type":"shadeColor","targetValue":[0,1,0,0]}]}}}
                    """
                    |> modernModel

                let a, b = expressionFrames m
                Expect.isGreaterThan (average redChannel a) 150. "red albedo"
                Expect.isGreaterThan (average greenChannel b) 150. "green albedo"
                Expect.isLessThan (average redChannel b) 40. "red removed"

                let dark =
                    { m with
                        Vertices = m.Vertices |> Array.map (fun v -> { v with Normal = Vector3.UnitZ })
                    }

                let _, litShade = expressionFrames dark
                Expect.isGreaterThan (average greenChannel litShade) 180. "shade color applied"
            }
            testSequenced
            <| test "GPU outline binds update inverted hull ink with fractional lighting and independent picking" {
                let source =
                    modern
                    |> withMaterial
                        """
                    "pbrMetallicRoughness":{"baseColorFactor":[0,0,0,1]},
                    "extensions":{"VRMC_materials_mtoon":{"shadeColorFactor":[0,0,0],"outlineWidthMode":"screenCoordinates","outlineWidthFactor":0.03,
                         "outlineColorFactor":[1,0,0],"outlineLightingMixFactor":0.25}}
                    """
                    |> withRig
                        """
                    "expressions":{"preset":{"happy":{"materialColorBinds":[
                        {"material":0,"type":"outlineColor","targetValue":[0,1,0,0]}]}}}
                    """

                let render (mix: string) =
                    let model = modernModel (source.Replace("0.25}}", mix + "}}"))

                    let m =
                        { model with
                            Indices = Array.rev model.Indices
                            Vertices = model.Vertices |> Array.map (fun v -> { v with Normal = Vector3.UnitX })
                        }

                    let a, b = expressionFrames m
                    Expect.isTrue (Array.forall (fun w -> materialId w = 0) b) "outline has no hit"
                    Expect.isGreaterThan (Array.maxBy redChannel a |> redChannel) 0 "visible red outline"
                    Array.maxBy greenChannel b |> greenChannel

                let full = render "0"
                let partial = render "0.25"
                Expect.isGreaterThan partial 100 "green outline"
                Expect.isLessThan partial full "fractional mix darkens ink"
            }
            testSequenced
            <| test "GPU texture transforms shift the sampled texel and restore the base UV" {
                let m =
                    modern
                    |> withMaterial
                        """
                    "pbrMetallicRoughness":{"baseColorTexture":{"index":0,"extensions":{
                      "KHR_texture_transform":{"scale":[0.25,0],"offset":[0.0625,0.5]}}}}
                    """
                    |> withRig
                        """"expressions":{"preset":{"happy":{"textureTransformBinds":[{"material":0,"scale":[0.5,1],"offset":[0.375,0]}]}}}"""
                    |> modernModel

                let pixels = [| 255uy; 0uy; 0uy; 255uy; 0uy; 170uy; 0uy; 255uy |]
                pixels.CopyTo(m.Textures[0].Rgba, 0)

                let model =
                    { m with
                        Vertices = m.Vertices |> Array.map (fun v -> { v with UV = Vector2(0.75f, 0.5f) })
                    }

                let a, b = expressionFrames model
                Expect.isGreaterThan (average redChannel a - average greenChannel a) 100. "red first texel"
                Expect.isGreaterThan (average greenChannel b - average redChannel b) 100. "green second texel"

                let staticFrame =
                    pixelsOf
                        { model with
                            Rig =
                                { model.Rig with
                                    ExpressionRules = [||]
                                }
                        }

                Expect.sequenceEqual staticFrame a "initial transform also uploads without any material rules"
            }
            testSequenced
            <| test "GPU blue shade is independent of red base color for shared, duplicate and absent maps" {
                let renderShade shadeMap expected =
                    let model =
                        modern.Replace(""""bufferView":0,"mimeType":""", """"bufferView":7,"mimeType":""")
                        |> withMaterial (
                            """
                            "pbrMetallicRoughness":{"baseColorTexture":{"index":0},"baseColorFactor":[1,0,0,1]},
                            "extensions":{"VRMC_materials_mtoon":{"shadeColorFactor":[0,0,1]"""
                            + shadeMap
                            + "}}"
                        )
                        |> modernModel

                    Expect.equal (toon model.Materials[0]).ShadeTexture expected "authored shade map"

                    for image in model.Textures do
                        Array.Fill(image.Rgba, 255uy)

                    pixelsOf
                        { model with
                            Vertices = model.Vertices |> Array.map (fun v -> { v with Normal = Vector3.UnitZ })
                        }

                let duplicate = renderShade ""","shadeMultiplyTexture":{"index":1}""" 1
                Expect.isGreaterThan (average blueChannel duplicate) 180. "blue shade"
                Expect.isGreaterThan (average blueChannel duplicate - average redChannel duplicate) 50. "blue dominates"
                Expect.sequenceEqual (renderShade ""","shadeMultiplyTexture":{"index":0}""" 0) duplicate "shared map"
                Expect.sequenceEqual (renderShade "" -1) duplicate "white fallback"
            }
            testSequenced
            <| test "GPU shadeMultiplyTexture replaces albedo on the unlit side and matcap color changes dynamically" {
                let source =
                    modern.Replace(""""bufferView":0,"mimeType":""", """"bufferView":7,"mimeType":""")
                    |> withMaterial
                        """
                    "pbrMetallicRoughness":{"baseColorTexture":{"index":0}},
                    "extensions":{"VRMC_materials_mtoon":{"shadeMultiplyTexture":{"index":1}}}
                    """

                let model = modernModel source
                Expect.equal model.Textures.Length 2 "independent images"

                let solid r g b =
                    {
                        Width = 1
                        Height = 1
                        Rgba = [| r; g; b; 255uy |]
                    }

                let transparentBlue = solid 0uy 0uy 255uy
                transparentBlue.Rgba[3] <- 0uy

                let m =
                    { model with
                        Textures = [| solid 255uy 0uy 0uy; transparentBlue |]
                    }

                let lit = pixelsOf m

                let shade =
                    pixelsOf
                        { m with
                            Vertices = m.Vertices |> Array.map (fun v -> { v with Normal = Vector3.UnitZ })
                        }

                Expect.isGreaterThan (average redChannel lit - average blueChannel lit) 100. "red lit side"

                Expect.isGreaterThan
                    (average blueChannel shade - average blueChannel lit)
                    100.
                    "blue survives zero alpha"

                Expect.equal transparentBlue.Rgba[3] 0uy "caller retains original shade pixels"
                Expect.isLessThan (average redChannel shade) (average redChannel lit) "lit color recedes"

                let capSource =
                    modern
                    |> withMaterial
                        """
                      "pbrMetallicRoughness":{"baseColorFactor":[0,0,0,1]},
                      "extensions":{"VRMC_materials_mtoon":{"matcapTexture":{"index":0},"matcapFactor":[1,0,0]}}
                    """
                    |> withRig
                        """"expressions":{"preset":{"happy":{"materialColorBinds":[{"material":0,"type":"matcapColor","targetValue":[0,0,1,0]}]}}}"""

                let renderCap source =
                    let cap = modernModel source
                    Expect.equal cap.Materials[0].SphereTexture 0 "matcap texture retained"
                    Expect.equal cap.Materials[0].SphereMode 2 "additive matcap"

                    expressionFrames
                        { cap with
                            Textures = [| solid 255uy 255uy 255uy |]
                        }

                let a, b = renderCap capSource
                Expect.isGreaterThan (average redChannel a - average redChannel b) 100. "red matcap disabled"
                Expect.isGreaterThan (average blueChannel b - average blueChannel a) 100. "blue matcap enabled"

                let dark, active = renderCap (capSource.Replace("[1,0,0]", "[0,0,0]"))
                Expect.isLessThan (average redChannel dark + average blueChannel dark) 40. "matcap off at rest"
                Expect.sequenceEqual active b "bind activates a zero-gain matcap"
            }
            testSequenced
            <| test "GPU applies negative default morph weights to the triangle width" {
                let model = modern |> withNodes """{"mesh":0,"weights":[-1]}""" |> modernModel
                close (Animator.Evaluator(model).Evaluate Scene.initial).MorphWeights[0] -1.f

                let coverage m =
                    pixelsOf m |> Array.sumBy (fun word -> if materialId word > 0 then 1. else 0.)

                // Vertex 1 moves by -0.2 along X while the height and camera stay fixed.
                let ratio = coverage model / coverage (modernModel modern)
                Expect.isLessThan (abs (ratio - 0.8)) 0.02 "negative weight reduces area by one fifth"
            }
            testSequenced
            <| test "GPU normal deltas share a target weight with positions and change lighting without model scaling" {
                let data =
                    modern.Replace(""""POSITION":4""", """"POSITION":4,"NORMAL":1""")
                    |> withMaterial """"extensions":{"VRMC_materials_mtoon":{"shadeColorFactor":[0,0,0]}}"""
                    |> withRig
                        """"expressions":{"preset":{"happy":{"morphTargetBinds":[{"node":0,"index":0,"weight":1}]}}}"""
                    |> modernBytes
                // Use the same accessor as a delta, then set base normals separately.
                for i in 0..2 do
                    BitConverter.GetBytes(-2.f).CopyTo(data, data.Length - 268 + 44 + 12 * i)

                let m = load data
                Expect.equal (Morph.normals m.Morphs[0]).Length 3 "dense normal deltas"
                Expect.equal (Morph.vertices m.Morphs[0]).Length 1 "sparse positions"
                let struct (_, d) = (Morph.normals m.Morphs[0])[0]
                nearby d (2.f * Vector3.UnitZ)

                let a, b =
                    expressionFrames
                        { m with
                            Vertices = m.Vertices |> Array.map (fun v -> { v with Normal = -Vector3.UnitZ })
                        }

                Expect.isGreaterThan (average redChannel a - average redChannel b) 35. "normal flipped to unlit"
            }
            test "Z reflection converts coordinates, normals and front winding" {
                let model = modernModel modern
                Expect.equal model.Name "Modern" "metadata"
                Expect.equal model.BindLayout BindLayout.TranslationOnly "origin mesh uses identity palette"
                Expect.equal model.Indices [| 0; 2; 1 |] "clockwise"
                nearby model.Vertices[1].Position (Vector3(12.5f, 0.f, -5.f))
                nearby model.Vertices[2].Normal (-Vector3.UnitZ)
                let a, b, c = model.Vertices[0], model.Vertices[2], model.Vertices[1]
                nearby (Vector3.Normalize(Vector3.Cross(b.Position - a.Position, c.Position - a.Position))) a.Normal
                close model.Height 25.f
            }
            testSequenced
            <| test "GPU culls the back, keeps the reflected front and picks only covered pixels" {
                for nodes in [ """{"mesh":0}"""; """{"mesh":0,"scale":[-1,1,1]}""" ] do
                    let model = modern |> withNodes nodes |> modernModel
                    let front = pixelsOf model
                    let covered = front |> Array.filter (fun w -> materialId w = 1)
                    Expect.isGreaterThan covered.Length 1500 "front rendered"
                    Expect.isTrue (covered |> Array.exists (fun w -> redChannel w > 100)) "lit"
                    Expect.equal (materialId front[0]) 0 "background has no pick"

                    let back =
                        pixelsOf
                            { model with
                                Indices = Array.rev model.Indices
                            }

                    Expect.isTrue (back |> Array.forall (fun w -> materialId w = 0)) "culled back"
            }
            testSequenced
            <| test "affine matrix hierarchy, rest bounds, inverse transpose and GPU lighting match baked geometry" {
                let data =
                    modern
                    |> withNodes
                        """{"matrix":[0,2,0,0,-3,0,0,0,0,0,0.5,0,1,2,3,1],"children":[1]},{"translation":[1,0,0],"mesh":0}"""
                    |> modernBytes

                for i = 0 to 2 do
                    BitConverter.GetBytes(1.f).CopyTo(data, data.Length - 268 + 36 + 12 * i)

                let model = load data
                let bind = affine model

                let m =
                    Matrix4x4.CreateTranslation(12.5f, 0.f, 0.f)
                    * Matrix4x4.CreateScale(2.f, 3.f, 0.5f)
                    * Matrix4x4.CreateRotationZ(MathF.PI / 2.f)
                    * Matrix4x4.CreateTranslation(12.5f, 25.f, -37.5f)

                nearby model.Bones[1].Position m.Translation
                nearby model.Vertices[0].Position (Vector3(0.f, 0.f, -5.f))
                close model.Height 25.f
                let pose = Animator.Evaluator(model).Evaluate Scene.initial
                let _, inv = Matrix4x4.Invert m

                let normal n =
                    Vector3.Normalize(Vector3.TransformNormal(n, Matrix4x4.Transpose inv))

                let v = model.Vertices[0]
                let expected = normal v.Normal
                nearby (Skinning.Evaluator(pose.Matrices).Normal(v, v.Normal)) expected
                nearby (vertexAt model pose 2) (Vector3.Transform(model.Vertices[2].Position, m))
                let struct (low, high) = Scene.positionBounds model Scene.initial
                nearby low (Vector3(-62.5f, 50.f, -40.f))
                nearby high (Vector3(12.5f, 75.f, -40.f))
                nearby (Camera.faceAnchor model) (Vector3(-25.f, 72.125f, -40.f))

                let baked =
                    model.Vertices
                    |> Array.map (fun v ->
                        { v with
                            Position = Vector3.Transform(v.Position, bind.RestWorld[1])
                            Normal = normal v.Normal
                            Bones = [| 0 |]
                        })

                let reference =
                    pixelsOf
                        { model with
                            BindLayout = BindLayout.TranslationOnly
                            Vertices = baked
                        }

                let actual = pixelsOf model
                let mutable compared = 0

                for i = 0 to actual.Length - 1 do
                    if materialId reference[i] > 0 && materialId actual[i] > 0 then
                        compared <- compared + 1

                        Expect.isLessThan
                            (abs (redChannel reference[i] - redChannel actual[i]))
                            3
                            "GPU inverse transpose"

                Expect.isGreaterThan compared 1000 "visible pixels"
            }
            test "blend the linear parts before applying inverse transpose, including small scales and reflections" {
                let model = modernModel modern

                let v =
                    { model.Vertices[0] with
                        Bones = [| 0; 1 |]
                        Weights = [| 0.35f; 0.65f |]
                    }

                let n = Vector3.Normalize(Vector3(1.f, 2.f, -3.f))

                for scale in [ 1.f; 0.0001f; -1.f ] do
                    let a =
                        Matrix4x4.CreateScale(2.f, 1.f, 3.f)
                        * Matrix4x4.CreateRotationX(0.45f)
                        * Matrix4x4.CreateScale(scale)

                    let b =
                        Matrix4x4.CreateScale(1.f, 4.f, 0.8f)
                        * Matrix4x4.CreateRotationZ(-0.6f)
                        * Matrix4x4.CreateScale(scale)

                    let ok, inv = Matrix4x4.Invert(a * 0.35f + b * 0.65f)
                    Expect.isTrue ok "invertible blend"

                    let expected =
                        Vector3.Normalize(Vector3.TransformNormal(n, Matrix4x4.Transpose inv))

                    nearby (Skinning.Evaluator([| a; b |]).Normal(v, n)) expected

                let singular = Matrix4x4.CreateScale(0.f, 2.f, 3.f)
                nearby (Skinning.normal singular n) (Vector3.Normalize(Vector3.TransformNormal(n, singular)))
            }
            test "skinned rotated and scaled hierarchy computes full IBM conjugation, bounds and animation" {
                let source =
                    modern
                    |> withSkin
                    |> withNodes
                        """{"mesh":0,"skin":0},{"children":[2],"rotation":[0,0.70710678,0,0.70710678],"scale":[2,3,1]},{"rotation":[0.258819,0,0,0.9659258],"translation":[1,1,0]}"""
                    |> withRig """"humanoid":{"humanBones":{"head":{"node":2}}}"""

                let data = modernBytes source
                let offset = data.Length - 268 + 128

                let ibm =
                    Matrix4x4.CreateRotationY(0.35f) * Matrix4x4.CreateTranslation(1.f, -0.5f, 0.2f)

                for i = 0 to 3 do
                    for j = 0 to 3 do
                        BitConverter.GetBytes(ibm[i, j]).CopyTo(data, offset + 16 * i + 4 * j)

                let model = load data
                let bind = affine model

                let expected =
                    Matrix4x4.CreateRotationY(-0.35f)
                    * Matrix4x4.CreateTranslation(12.5f, -6.25f, -2.5f)

                let rest = expected * bind.RestWorld[2]

                let points =
                    model.Vertices |> Array.map (fun v -> Vector3.Transform(v.Position, rest))

                close model.Height ((points |> Array.map _.Y |> Array.max) - (points |> Array.map _.Y |> Array.min))

                let state =
                    { Scene.initial with
                        Gaze = Vector2(-1.f, 0.5f)
                    }

                let pose = Animator.Evaluator(model).Evaluate state
                let animated = rest * pose.HeadTransform
                let ok, inverted = Matrix4x4.Invert animated
                Expect.isTrue ok "nonsingular animated matrix"
                let evaluator = Skinning.Evaluator(pose.Matrices)

                for i = 0 to 2 do
                    let v = model.Vertices[i]
                    nearby (vertexAt model pose i) (Vector3.Transform(v.Position, animated))

                    nearby
                        (evaluator.Normal(v, v.Normal))
                        (Vector3.Normalize(Vector3.TransformNormal(v.Normal, Matrix4x4.Transpose inverted)))
            }
            testSequenced
            <| test "skin slots deduplicate exact pairs and preserve a distinct omitted identity bind" {
                let data =
                    modern
                    |> withSkin
                    |> withNodes
                        """{"mesh":0,"skin":0},{"mesh":0,"skin":1},{"translation":[1,0,1]},{"mesh":0,"skin":2}"""
                    |> modernBytes

                BitConverter.GetBytes(-2.f).CopyTo(data, data.Length - 268 + 128 + 48)
                BitConverter.GetBytes(0.25f).CopyTo(data, data.Length - 268 + 128 + 56)
                let model = load data
                let bind = affine model
                Expect.equal bind.Palette.Length 2 "two inverse binds for joint 2"

                Expect.equal
                    (model.Vertices |> Array.map (fun v -> v.Bones[0]))
                    [| 0; 0; 0; 1; 1; 1; 0; 0; 0 |]
                    "slot ids"

                Expect.equal bind.Palette[1].InverseBind Matrix4x4.Identity "glTF default"
                let pose = Animator.Evaluator(model).Evaluate Scene.initial
                nearby (vertexAt model pose 0) (Vector3(-12.5f, 0.f, -20.625f))
                nearby (vertexAt model pose 3) (Vector3(12.5f, 0.f, -17.5f))
                Expect.equal pose.HeadTransform Matrix4x4.Identity "unbound head"
                let pixels = pixelsOf model

                for half in [ 0; 1 ] do
                    let mutable covered = 0

                    for y = 0 to 127 do
                        for x = 0 to 63 do
                            if materialId pixels[y * 128 + 64 * half + x] = 1 then
                                covered <- covered + 1

                    Expect.isGreaterThan covered 400 "both skin instances rendered"
            }
            test "90 degree parent and rotated head retain model-space gaze, head basis and rigid attachment" {
                let source = modern |> withRig """"humanoid":{"humanBones":{"head":{"node":1}}}"""

                let model =
                    source
                    |> withNodes
                        """{"rotation":[0,0,0.70710678,0.70710678],"children":[1]},{"translation":[1,0,0],"rotation":[0,0.258819,0,0.9659258],"children":[2]},{"mesh":0,"translation":[0,0,1]}"""
                    |> modernModel

                let bind = affine model
                Expect.equal bind.Palette.Length 1 "head is absent from the palette"
                Expect.equal bind.Palette[0].Node 2 "rigid mesh slot"

                let reference =
                    source
                    |> withNodes """{"children":[1]},{"translation":[0,1,0],"children":[2]},{"mesh":0}"""
                    |> modernModel

                let state =
                    { Scene.initial with
                        Gaze = Vector2(1.f, 0.7f)
                        Time = 1.7
                    }

                let pose = Animator.Evaluator(model).Evaluate state
                let expected = (Animator.Evaluator(reference).Evaluate state).HeadTransform
                let struct (fwd, up) = GpuRaster.headAxes pose.HeadTransform
                let struct (f, u) = GpuRaster.headAxes expected
                nearby fwd f
                nearby up u
                nearby (Vector3.Transform(model.Bones[1].Position, pose.HeadTransform)) model.Bones[1].Position

                nearby
                    (vertexAt model pose 1)
                    (Vector3.Transform(model.Vertices[1].Position, bind.RestWorld[2] * expected))
            }
            test "VRM 1.0 rejects conflicting extensions, corrupt matrices, invalid scales and external resources" {
                for source in
                    [
                        modern.Replace("VRMC_vrm", "other")
                        modern.Replace("1.0", "2.1")
                        modern.Replace(""""VRMC_vrm":""", """"VRM":{},"VRMC_vrm":""")
                        modern.Replace(""""asset":""", """"extensionsRequired":["unknown"],"asset":""")
                        modern.Replace(""""mimeType":""", """"uri":"external.png","mimeType":""")
                        modern
                        |> withNodes """{"mesh":0,"matrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"rotation":[0,0,0,1]}"""
                        modern |> withNodes """{"mesh":0,"matrix":[1,0,0,0,0,1,0,0,0,0,1,1,0,0,0,1]}"""
                        modern
                        |> withNodes """{"mesh":0,"matrix":[1,0.01,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}"""
                        modern |> withNodes """{"mesh":0,"scale":[1,0,1]}"""
                        modern |> withNodes """{"mesh":0,"rotation":[0,0,0,0]}"""
                        modern
                        |> withNodes """{"mesh":0,"scale":[-1,1,1]}"""
                        |> withRig """"humanoid":{"humanBones":{"hips":{"node":0}}}"""
                        modern |> withSkin |> withNodes """{"mesh":0,"skin":0},{},{"scale":[1,-1,1]}"""
                        modern |> withSkin |> withNodes """{"mesh":0,"skin":0,"scale":[1,1,-1]},{},{}"""
                    ] do
                    Expect.throwsT<InvalidDataException> (fun () -> modernModel source |> ignore) "invalid VRM"

                let data =
                    modern |> withSkin |> withNodes """{"mesh":0,"skin":0},{},{}""" |> modernBytes

                Array.Clear(data, data.Length - 268 + 128, 64)
                Expect.throwsT<InvalidDataException> (fun () -> load data |> ignore) "singular inverse bind"
            }
            test "preset and custom expressions target instances, with normalized weights and gaze ranges" {
                let model =
                    modern
                    |> withNodes """{"mesh":0},{"mesh":0,"translation":[1,0,0]}"""
                    |> withRig
                        """
                "humanoid":{"humanBones":{"head":{"node":0},"leftEye":{"node":1}}},
                "lookAt":{"type":"expression","rangeMapVerticalUp":{"inputMaxValue":5,"outputScale":0.8}},
                "expressions":{
                  "preset":{"happy":{"morphTargetBinds":[{"node":1,"index":0,"weight":0.4}]},
                  "lookUp":{"morphTargetBinds":[{"node":0,"index":0,"weight":0.5}]},
                  "neutral":{},"blinkLeft":{},"blinkRight":{},"blink":{},"angry":{},"sad":{},"relaxed":{},"surprised":{},
                  "aa":{},"ih":{},"ou":{},"ee":{},"oh":{},"lookLeft":{},"lookRight":{},"lookDown":{}},
                  "custom":{"special":{"morphTargetBinds":[{"node":0,"index":0,"weight":0.6}]}}}
                """
                    |> modernModel

                Expect.equal model.Rig.Gaze GazeMode.Expression "expression gaze"
                Expect.equal model.Rig.Humanoid.LeftEye 1 "dictionary"
                let e = model.Rig.Expressions

                Expect.equal
                    [
                        e.Happy
                        e.LookUp
                        e.Neutral
                        e.BlinkLeft
                        e.BlinkRight
                        e.Blink
                        e.Angry
                        e.Sad
                        e.Relaxed
                        e.Surprise
                        e.MouthA
                        e.MouthI
                        e.MouthU
                        e.MouthE
                        e.MouthO
                        e.LookLeft
                        e.LookRight
                        e.LookDown
                    ]
                    [ 2..19 ]
                    "all presets"

                Expect.equal (Morph.groups model.Morphs[e.Happy]) [| struct (1, 0.4f) |] "second node"
                Expect.equal (Morph.groups model.Morphs[20]) [| struct (0, 0.6f) |] "custom"

                Expect.equal
                    (Morph.vertices model.Morphs[1] |> Array.map (fun struct (i, _) -> i))
                    [| 4 |]
                    "second instance sparse delta"

                let pose =
                    Animator.Evaluator(model).Evaluate
                        { Scene.initial with
                            Expression = Expression.Happy
                            Gaze = Vector2.UnitY
                        }

                close pose.MorphWeights[0] 0.4f
                close pose.MorphWeights[1] 0.3f

                Expect.equal
                    (modern |> withRig """"lookAt":{"type":"bone"}""" |> modernModel).Rig.Gaze
                    GazeMode.Bone
                    "bone"
            }
            test "MToon linear factors, queues, matcap and independent green-channel outline transform" {
                let source =
                    modern.Replace(
                        """"materials":[{}]""",
                        """
              "materials":[
                {"pbrMetallicRoughness":{"baseColorFactor":[0.21404114,0.5,0.1,0.2]},
                 "extensions":{"VRMC_materials_mtoon":{"shadeColorFactor":[0.25,0.5,1.2],"shadingShiftFactor":-0.2,
                   "shadingToonyFactor":0.75,"renderQueueOffsetNumber":8,"outlineWidthMode":"worldCoordinates",
                   "outlineWidthFactor":0.02,"outlineColorFactor":[0.35,0.2,-1],
                   "outlineWidthMultiplyTexture":{"index":0,"extensions":{"KHR_texture_transform":{"offset":[0.25,0]}}}}}},
                {"alphaMode":"MASK","doubleSided":true,"alphaCutoff":0.3,"extensions":{"VRMC_materials_mtoon":{"renderQueueOffsetNumber":3}}},
                {"alphaMode":"BLEND","extensions":{"VRMC_materials_mtoon":{"transparentWithZWrite":true,"renderQueueOffsetNumber":15}}},
                {"alphaMode":"BLEND","extensions":{"VRMC_materials_mtoon":{"renderQueueOffsetNumber":-5,
                   "outlineWidthMode":"screenCoordinates","outlineWidthFactor":0.01,"outlineLightingMixFactor":0.25}}},
                {"extensions":{"KHR_materials_unlit":{}}}
              ]"""
                    )

                let data = modernBytes source
                // Two opaque texels, pure green followed by pure red.
                Convert
                    .FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEUlEQVR4nGNg+M/w/z8Dw38AEPgD/UA2GL8AAAAASUVORK5CYII="
                    )
                    .CopyTo(data, data.Length - 268 + 192)

                let model = load data

                let materials = Array.map toon model.Materials

                Expect.equal
                    (materials |> Array.map (fun t -> t.AlphaPolicy, t.RenderQueue))
                    [|
                        AlphaPolicy.Opaque, 2000
                        AlphaPolicy.Mask 0.3f, 2450
                        AlphaPolicy.BlendWithDepth, 2510
                        AlphaPolicy.Blend, 2995
                        AlphaPolicy.Opaque, 2000
                    |]
                    "queue mapping"

                Expect.equal materials[1].CullMode CullMode.None "double sided"
                let a = materials[0]
                close model.Materials[0].Diffuse.X 0.5f
                close model.Materials[0].Diffuse.W 1.f
                nearby a.ShadeColor (Vector3(0.25f, 0.5f, 1.f))
                Expect.equal model.Materials[0].EdgeColor (Vector4(0.35f, 0.2f, 0.f, 1.f)) "linear outline"
                close a.ShadeShift -0.2f
                close a.ShadeToony 0.75f
                close a.OutlineLightingMixFactor 1.f
                close materials[3].OutlineLightingMixFactor 0.25f
                Expect.equal a.Outline (OutlineMode.World 0.25f) "model units"
                Expect.equal materials[3].Outline (OutlineMode.Screen 0.01f) "screen units"
                Expect.equal model.Vertices[0].UV Vector2.Zero "mask UV independent"
                close model.Vertices[0].EdgeScale 1.f
                close model.Vertices[1].EdgeScale 0.f
                Expect.isEmpty model.Textures "mask only"

                let cap =
                    modern.Replace(
                        """"materials":[{}]""",
                        """"materials":[{"extensions":{"VRMC_materials_mtoon":{"matcapTexture":{"index":0},"matcapFactor":[0.5,0.5,0.5]}}}]"""
                    )
                    |> modernModel

                Expect.equal cap.Materials[0].SphereMode 2 "additive matcap"
                nearby (toon cap.Materials[0]).MatcapFactor (Vector3 0.5f)
            }
            test "VRMC_springBone uses local axes, passive descendants, standard Z offsets and per-joint limits" {
                let source =
                    (modern
                     |> withNodes
                         """{"children":[1]},{"children":[2],"rotation":[0,0,0.70710678,0.70710678],"scale":[2,1,1]},{"translation":[1,0,0],"children":[3]},{"translation":[1,0,0],"mesh":0}""")
                        .Replace(
                            """"VRMC_vrm":""",
                            """
                    "VRMC_springBone":{"specVersion":"1.0",
                       "colliders":[{"node":0,"shape":{"sphere":{"offset":[1,2,3],"radius":0.2}}},
                         {"node":0,"extensions":{"VRMC_springBone_extended_collider":{"shape":{"capsule":{"offset":[1,2,3],"tail":[4,5,6],"radius":0.1}}}}}],
                       "colliderGroups":[{"colliders":[0,1]}],
                       "springs":[{"joints":[{"node":3}]},{"center":0,"colliderGroups":[0,0],"joints":[
                         {"node":1,"hitRadius":0.1,"gravityPower":1,"gravityDir":[0,0,1],"stiffness":0.25},
                         {"node":2,"gravityDir":[0,0,0]},{"node":3}]}]},
                    "VRMC_vrm":"""
                        )

                let model = modernModel source
                let springs = model.Rig.Springs
                Expect.equal springs.Chains.Length 1 "skip singletons"
                let chain = springs.Chains[0]
                Expect.equal chain.Center (Some 0) "center"
                Expect.equal chain.ColliderGroups [| 0 |] "dedup"
                let colliders = springs.ColliderGroups[0]
                nearby colliders[0].Offset (Vector3(12.5f, 25.f, -37.5f))
                nearby colliders[1].Tail (Vector3(50.f, 62.5f, -75.f))
                Expect.isTrue colliders[1].IsCapsule "extended capsule"
                let joints = chain.Joints
                close joints[0].Stiffness 3.125f
                close joints[0].GravityPower 12.5f
                close joints[0].HitRadius 1.25f
                nearby joints[0].GravityDir (-Vector3.UnitZ)
                nearby joints[1].GravityDir Vector3.Zero
                nearby joints[2].GravityDir (-Vector3.UnitY)
                let initial = atTime (StageRenderer.createAnimator model (Some "authored")) 0.
                nearby initial.Matrices[0].Translation (Vector3(0.f, 50.f, 0.f))
                let step = firstStep model
                Expect.isLessThan step.Matrices[0].Translation.Z -0.00001f "moved toward reflected gravity"

                for shape in
                    [
                        """"cone":{"angle":0}"""
                        """"hinge":{"angle":0}"""
                        """"spherical":{"yaw":0,"pitch":0}"""
                    ] do
                    let limited =
                        source.Replace(
                            """"node":1,"hitRadius":""",
                            """"node":1,"extensions":{"VRMC_springBone_limit":{"limit":{"""
                            + shape
                            + """}}},"hitRadius":"""
                        )
                        |> modernModel

                    nearby (firstStep limited).Matrices[0].Translation (Vector3(0.f, 50.f, 0.f))

                let inside = source.Replace(""""capsule":{""", """"capsule":{"inside":true,""")
                Expect.equal (modernModel inside).Rig.Springs.ColliderGroups[0].Length 1 "skip optional inside"

                let required =
                    inside.Replace(
                        """"asset":""",
                        """"extensionsRequired":["VRMC_springBone_extended_collider"],"asset":"""
                    )

                Expect.throwsT<InvalidDataException>
                    (fun () -> modernModel required |> ignore)
                    "cannot ignore required inside"
            }
            test "required extension allow-list and normalized quantized positions and normals" {
                let source =
                    modern
                        .Replace(
                            """"asset":""",
                            """"extensionsRequired":["VRMC_vrm","VRMC_materials_mtoon","VRMC_springBone","VRMC_springBone_extended_collider","VRMC_springBone_limit","VRMC_node_constraint","KHR_materials_unlit","KHR_texture_transform","KHR_mesh_quantization"],"asset":"""
                        )
                        .Replace(
                            """"bufferView":0,"componentType":5126""",
                            """"bufferView":0,"normalized":true,"componentType":5123"""
                        )
                        .Replace(
                            """"bufferView":1,"componentType":5126""",
                            """"bufferView":1,"normalized":true,"componentType":5120"""
                        )

                let data = modernBytes source
                let start = data.Length - 268
                Array.Clear(data, start, 72)

                for i in [ 6; 7; 14; 15 ] do
                    data[start + i] <- 255uy

                for i in 0..2 do
                    data[start + 36 + i * 3] <- 128uy
                    data[start + 38 + i * 3] <- 127uy

                let model = load data
                close model.Height 12.5f
                nearby model.Vertices[0].Normal (Vector3.Normalize(Vector3(-1.f, 0.f, -1.f)))
            }
        ]

let tests =
    testList
        "unit.vrm"
        [
            modernTests
            test "GLB rejects malformed chunks, views, sparse indices, incompatible rigs and external resources" {
                let reject data =
                    Expect.throwsT<InvalidDataException> (fun () -> load data |> ignore) "malformed GLB"

                let data = fixture json
                reject data[.. data.Length - 2]

                for i in [ 12; data.Length - 276; data.Length - 268 + 101; data.Length - 268 + 128 + 3 ] do
                    let corrupt = Array.copy data
                    corrupt[i] <- 255uy
                    reject corrupt

                for key, replacement in
                    [
                        "\"VRM\":", "\"VRMC_vrm\":"
                        "\"VRM\":", "\"other\":"
                        "\"POSITION\":0", "\"POSITION\":null"
                        "\"asset\":", "\"extensionsRequired\":[\"unsupported\"],\"asset\":"
                        "\"byteLength\":36", "\"byteLength\":35"
                        "\"byteOffset\":192", "\"byteOffset\":2147483647"
                        "\"componentType\":5126", "\"byteOffset\":2147483644,\"componentType\":5126"
                        "\"byteLength\":266", "\"byteLength\":266,\"uri\":\"external.bin\""
                        "\"mimeType\":", "\"uri\":\"external.png\",\"mimeType\":"
                        "\"material\":0", "\"mode\":5,\"material\":0"
                        "\"mesh\":0", "\"scale\":[1,1.1,1],\"mesh\":0"
                        "\"mesh\":0", "\"rotation\":[0,1,0,0],\"mesh\":0"
                        "\"children\":[2,3]", "\"children\":[1,2,3]"
                        "\"stiffiness\":0.23", "\"stiffiness\":-0.01"
                        "\"stiffiness\":0.23", "\"stiffness\":3e38"
                        "\"gravityPower\":0.3", "\"gravityPower\":3e38"
                        "\"hitRadius\":0.04", "\"hitRadius\":-0.01"
                        "\"bones\":[1,5]", "\"bones\":[1,5],\"dragForce\":1.01"
                        "\"bones\":[1,5]", "\"bones\":[1,5],\"dragForce\":-0.01"
                    ] do
                    reject (fixture (json.Replace(key, replacement)))
            }
            test "null optional VRM fields use the same defaults as absent fields" {
                let source =
                    json
                        .Replace("\"center\":0", "\"center\":null")
                        .Replace("\"title\":\"fixture\"", "\"title\":null")
                        .Replace("\"shader\":", "\"name\":null,\"shader\":")
                        .Replace(
                            """"extensions":{"KHR_texture_transform":{"scale":[0.5,1],"offset":[0.25,0]}}""",
                            """"extensions":null"""
                        )
                        .Replace(""""extras":{"targetNames":["same","same","unused"]}""", """"extras":null""")

                let m = load (fixture source)
                Expect.equal m.Name "VRM" "title"
                Expect.equal m.Materials[0].Name "material0" "material name"
                Expect.equal m.Rig.Springs.Chains[0].Center None "spring center"
                Expect.equal m.Morphs[0].Name "mesh0.0" "target name"
                Expect.equal m.Vertices[0].UV Vector2.Zero "base texture transform"
            }
            test "Unity outline channels are bounded and unknown presets fall back to the group name" {
                let source =
                    json
                        .Replace("\"_Color\":", "\"_OutlineColor\":[-0.2,0.5,4,0.75],\"_Color\":")
                        .Replace(""""name":"happy","presetName":"joy",""", """"name":"joy","presetName":"Unknown",""")

                let m = load (fixture source)
                let edge = m.Materials[0].EdgeColor
                close edge.X 0.f
                close edge.Y 0.214041f
                close edge.Z 1.f
                close edge.W 0.75f
                Expect.equal m.Rig.Expressions.Happy 2 "case-insensitive unknown preset"
            }
            test "mesh instances, sparse morph identity, normalized groups and MToon masks" {
                let m = load (fixture json)
                Expect.equal m.Vertices.Length 3 "shared signature regardless of attribute order"
                Expect.equal m.Vertices[0].Position (Vector3(-12.5f, 0.f, 0.f)) "translated and mirrored"
                Expect.equal m.Vertices[0].Bones [| 0 |] "rigid mesh follows the translated mesh node"
                Expect.equal m.Vertices[2].Position (Vector3(-12.5f, 25.f, 0.f)) "scale"
                Expect.equal m.Vertices[0].Normal (-Vector3.UnitX) "normalized reflection"
                Expect.equal m.Indices [| 0; 2; 1; 0; 2; 1 |] "CW"
                Expect.equal m.Vertices[1].UV (Vector2(0.5f, 0.f)) "UV scale and translation"
                close m.Vertices[0].EdgeScale 0.f
                close m.Vertices[1].EdgeScale (80.f / 255.f)
                close m.Vertices[2].EdgeScale (160.f / 255.f)
                Expect.equal m.Textures.Length 2 "thumbnail skipped, transparent original and opaque copy"
                Expect.equal m.Textures[m.Materials[0].Texture].Rgba[3] 0uy "alpha retained"
                Expect.equal m.Textures[m.Materials[1].Texture].Rgba[3] 255uy "opaque RGB preserved"
                Expect.equal m.Materials[0].ToonTexture -1 "no false lighting ramp"

                match m.Materials[0].Surface with
                | MaterialSurface.PmxInferred -> failtest "explicit MToon"
                | MaterialSurface.AuthoredMToon a ->
                    Expect.equal a.AlphaPolicy AlphaPolicy.BlendWithDepth "authored depth"
                    Expect.equal a.ShadeTexture m.Materials[1].Texture "shade reuses the opaque copy of the blend map"
                    Expect.equal (toon m.Materials[1]).ShadeTexture -1 "unspecified legacy shade map"
                    Expect.equal a.CullMode CullMode.Front "front cull"
                    Expect.equal a.RenderQueue 2501 "default queue"
                    close a.ShadeColor.X 0.214041f
                    close m.Materials[0].Diffuse.X 0.5f
                    close a.ShadeShift -0.3f
                    close a.ShadeToony 0.9f
                    Expect.isTrue (a.AuthoredCompositing && a.OutlineLightingMixFactor = 1.f) "authored compositing"

                    match a.Outline with
                    | OutlineMode.World width -> close width 0.05f
                    | _ -> failtest "world outline"

                Expect.equal m.Morphs.Length 4 "two logical targets, two groups"

                Expect.equal
                    (Morph.vertices m.Morphs[0])
                    [| struct (1, Vector3(-2.5f, 0.f, 0.f)) |]
                    "noise pruned before scale"

                Expect.equal (Morph.groups m.Morphs[2]) [| struct (0, 0.4f) |] "percentage"
                Expect.equal m.Rig.Expressions.Happy 2 "joy"
                close (Animator.Evaluator(m).Evaluate Scene.initial).MorphWeights[1] 0.2f

                let other =
                    load (fixture (json.Replace("{},{}],\n \"skins\"", "{},{\"mesh\":0}],\n \"skins\"")))

                Expect.equal other.Vertices.Length 6 "per instance"
                Expect.equal other.Materials[0].Count 6 "merged ranges"
                Expect.equal other.Indices [| 0; 2; 1; 3; 5; 4; 0; 2; 1; 3; 5; 4 |] "stable per material"
                Expect.equal (Morph.groups other.Morphs[4]).Length 2 "group references both instances"
            }
            test "skin palette remaps interleaved normalized weights and validates joint slots" {
                let source =
                    json
                        .Replace("\"mesh\":0,\"translation\"", "\"mesh\":0,\"skin\":0,\"translation\"")
                        .Replace("\"NORMAL\":1", "\"JOINTS_0\":1,\"WEIGHTS_0\":6")
                        .Replace("\"byteOffset\":36", "\"byteOffset\":36,\"byteStride\":12")
                        .Replace(
                            """{"bufferView":1,"componentType":5126,"count":3,"type":"VEC3"}""",
                            """{"bufferView":1,"componentType":5121,"count":3,"type":"VEC4"}"""
                        )
                        .Replace(
                            """"MAT4"}]""",
                            """"MAT4"},{"bufferView":1,"byteOffset":4,"componentType":5121,"normalized":true,"count":3,"type":"VEC4"}]"""
                        )

                let data = fixture source
                let offset = data.Length - 268 + 36

                for i = 0 to 2 do
                    Array.Clear(data, offset + 12 * i, 8)
                    data[offset + 12 * i + 4] <- 204uy
                    data[offset + 12 * i + 5] <- 51uy

                let model = load data
                Expect.equal model.Bones[0].Position (Vector3(-12.5f, 0.f, 0.f)) "translated mesh node"
                Expect.equal model.Vertices[0].Position model.Bones[1].Position "bind origin stays at the joint"
                Expect.equal model.Vertices[1].Position (Vector3(12.5f, 0.f, 0.f)) "skinned bind-space offset"
                Expect.equal model.Vertices[1].Bones [| 1; 1; 1; 1 |] "skin palette"
                close model.Vertices[1].Weights[0] 0.8f
                close model.Vertices[1].Weights[1] 0.2f
                data[offset] <- 1uy
                Expect.throwsT<InvalidDataException> (fun () -> load data |> ignore) "outside skin palette"
            }
            test "omitted inverse bind matrices imply identity for every joint" {
                let source = json.Replace(",\"inverseBindMatrices\":5", "")
                load (fixture source) |> ignore
                let translated = source.Replace("\"joints\":[1]", "\"joints\":[1,2]")
                Expect.throwsT<InvalidDataException> (fun () -> load (fixture translated) |> ignore) "translated joint"
            }
            test "KHR texture rotation and Unity main texture offsets use glTF UV coordinates" {
                let source =
                    json
                        .Replace(""""scale":[0.5,1],"offset":[0.25,0]""", """"rotation":1.5707963267948966""")
                        .Replace(""""_MainTex":[0.25,0,0.5,1]""", """"_MainTex":[0.25,0.125,0.5,0.5]""")

                let m = load (fixture source)
                let rotated = m.Vertices[m.Indices[1]].UV
                close rotated.X 0.f
                close rotated.Y -1.f
                let fallback = m.Vertices[m.Indices[4]].UV
                close fallback.X 0.75f
                close fallback.Y 0.375f
            }
            test "legacy shade textures, default drag and sparse mirrored normal morphs" {
                let legacy =
                    json
                        .Replace(""""_ShadeTexture":0""", """"_ShadeTexture":1""")
                        .Replace(""""bufferView":0,"mimeType":""", """"bufferView":7,"mimeType":""")
                        .Replace(""""POSITION":4""", """"POSITION":4,"NORMAL":4""")
                    |> fixture
                    |> load

                close legacy.Rig.Springs.Chains[0].Joints[0].DragForce 0.4f

                match legacy.Materials[0].Surface with
                | MaterialSurface.AuthoredMToon toon -> Expect.equal toon.ShadeTexture 1 "distinct shade map"
                | MaterialSurface.PmxInferred -> failtest "missing legacy MToon"

                Expect.equal
                    (Morph.normals legacy.Morphs[0])
                    [| struct (1, Vector3(-0.2f, 0.f, 0.f)) |]
                    "pruned and reflected without scaling"
            }
            testSequenced
            <| test "GPU PMX multiplicative and additive material morphs preserve independent alpha" {
                let model = modernModel modern

                let material =
                    { model.Materials[0] with
                        Surface = MaterialSurface.PmxInferred
                    }

                let offset =
                    { Unchecked.defaultof<MaterialMorphOffset> with
                        Material = -1
                        TextureTint = Vector4.One
                        Diffuse = Vector4(0.f, 0.f, 0.f, 1.f)
                    }

                let withMorph offsets =
                    let morphs =
                        [|
                            {
                                Name = "にこり"
                                DefaultWeight = 0.f
                                Data = MorphData.Material offsets
                            }
                        |]

                    { model with
                        Materials = [| material |]
                        Morphs = morphs
                        Rig = RigBindings.pmx model.Bones morphs
                    }

                let add =
                    { offset with
                        IsAdditive = true
                        TextureTint = Vector4.Zero
                        Diffuse = Vector4.UnitX
                    }

                let _, red = expressionFrames (withMorph [| offset; add |])

                Expect.isGreaterThan
                    (average redChannel red - average greenChannel red)
                    80.
                    "multiplied to black then tinted"

                let _, hidden =
                    expressionFrames (
                        withMorph
                            [|
                                { offset with
                                    TextureTint = Vector4.Zero
                                }
                            |]
                    )

                Expect.isTrue (hidden |> Array.forall (fun w -> materialId w = 0)) "zero texture alpha hides all pixels"
            }
            test "outline-only masks stay on the CPU and opaque-only sources flatten alpha in place" {
                let maskOnly =
                    json
                        .Replace(""""_MainTex":0""", """"_MainTex":-1""")
                        .Replace(""""_ShadeTexture":0""", """"_ShadeTexture":-1""")
                    |> fixture
                    |> load

                Expect.isEmpty maskOnly.Textures "outline mask omitted from uploads"
                close maskOnly.Vertices[2].EdgeScale (160.f / 255.f)

                let opaque = load (fixture (json.Replace("\"_BlendMode\":3", "\"_BlendMode\":0")))
                Expect.equal opaque.Textures.Length 1 "one texture for both opaque materials"
                Expect.equal (opaque.Materials |> Array.map _.Texture) [| 0; 0 |] "same source"
                Expect.equal opaque.Textures[0].Rgba[3] 255uy "transparent texel made opaque"
                close opaque.Vertices[2].EdgeScale (160.f / 255.f)

                let shared =
                    json
                        .Replace("\"source\":1", "\"source\":0")
                        .Replace(
                            """"_MainTex":0,"_OutlineWidthTexture":0}""",
                            """"_SphereAdd":1,"_OutlineWidthTexture":0}"""
                        )
                    |> fixture
                    |> load

                Expect.equal shared.Textures.Length 2 "a sphere map shares the blend source through another slot"
                Expect.equal shared.Textures[shared.Materials[0].Texture].Rgba[3] 0uy "albedo keeps alpha"
                Expect.equal shared.Textures[shared.Materials[1].SphereTexture].Rgba[3] 255uy "sphere is opaque"
            }
            test "only conflicting referenced vertices split and inherit sparse morphs" {
                let source =
                    json.Replace("\"_OutlineWidthTexture\":0},", "\"_OutlineWidthTexture\":-1},")

                let split = load (fixture source)
                Expect.equal split.Vertices.Length 6 "two masks"
                Expect.equal split.Indices [| 0; 2; 1; 3; 4; 5 |] "new range"
                close split.Vertices[5].EdgeScale 1.f

                Expect.equal
                    (Morph.vertices split.Morphs[0] |> Array.map (fun struct (i, _) -> i))
                    [| 1; 5 |]
                    "copies deform together"
            }
            test "VRM spring branches have unique drivers and import scaled forces and Unity vectors" {
                let source =
                    json
                        .Replace("\"colliderGroups\":[0]", "\"colliderGroups\":[0,0]")
                        .Replace("\"bones\":[1,5]", "\"bones\":[1,5,3,1]")
                        .Replace("\"x\":1,\"y\":0,\"z\":0", "\"x\":3,\"y\":0,\"z\":4")

                let m = load (fixture source)
                let rig = m.Rig.Springs
                let paths = rig.Chains |> Array.map (fun c -> c.Joints |> Array.map _.Node)
                Expect.equal paths [| [| 1; 2 |]; [| 3; 4 |] |] "shared root drives the first branch only"
                let chain = rig.Chains[0]
                Expect.equal chain.ColliderGroups [| 0 |] "group reference"
                Expect.equal chain.Center (Some 0) "center"
                close chain.Joints[0].HitRadius 0.5f
                close chain.Joints[0].Stiffness (12.5f * 0.23f)
                close chain.Joints[0].GravityPower (12.5f * 0.3f)
                Expect.equal chain.Joints[0].GravityDir (Vector3(-0.6f, 0.f, -0.8f)) "unit direction"
                let sphere = rig.ColliderGroups[0][0]
                Expect.equal sphere.Offset (Vector3(-12.5f, 25.f, -37.5f)) "offset"
                close sphere.Radius 2.5f

                let zero = load (fixture (source.Replace("\"x\":3,\"y\":0,\"z\":4", "")))

                Expect.equal
                    zero.Rig.Springs.Chains[0].Joints[0].GravityDir
                    Vector3.Zero
                    "explicit zero direction disables gravity"

                let omitted =
                    load (fixture (source.Replace(",\"gravityDir\":{\"x\":3,\"y\":0,\"z\":4}", "")))

                Expect.equal
                    omitted.Rig.Springs.Chains[0].Joints[0].GravityDir
                    (-Vector3.UnitY)
                    "omitted direction defaults down"
            }
            test "VRM prefers the first distinct child and keeps the first child if all coincide" {
                let firstChild source =
                    let model = load (fixture source)
                    model.Rig.Springs.Chains[0].Joints[1].Node

                Expect.equal (firstChild (json.Replace("[2,3]", "[3,2]"))) 2 "skip coincident sibling"
                Expect.equal (firstChild (json.Replace("""{"translation":[1,0,0]}""", "{}"))) 2 "first sibling"
            }
            test "VRM rejects extreme finite spring parameters before simulation" {
                for key, replacement in
                    [
                        "\"radius\":0.2", "\"radius\":2e37"
                        "\"x\":1,\"y\":2", "\"x\":1e10,\"y\":2"
                        "\"hitRadius\":0.04", "\"hitRadius\":1e20"
                        "\"stiffiness\":0.23", "\"stiffiness\":2e37"
                        "\"gravityPower\":0.3", "\"gravityPower\":-2e37"
                        "\"gravityDir\":{\"x\":1", "\"gravityDir\":{\"x\":1e20"
                    ] do
                    Expect.throwsT<InvalidDataException>
                        (fun () -> load (fixture (json.Replace(key, replacement))) |> ignore)
                        key

                let bones = (strap 1).Bones
                let spring = chain [| 0; 1 |]

                for bad in
                    [
                        { joint 0 with HitRadius = 1e20f }
                        { joint 0 with Stiffness = 2e37f }
                        { joint 0 with GravityPower = -2e37f }
                        { joint 0 with
                            GravityDir = Vector3(1e20f)
                        }
                    ] do
                    rejectRig (
                        springModel
                            bones
                            [|
                                { spring with
                                    Joints = [| bad; joint 1 |]
                                }
                            |]
                            [||]
                    )

                let capsule =
                    {
                        Node = 0
                        Offset = Vector3.Zero
                        Tail = Vector3.UnitY
                        Radius = 0.1f
                        IsCapsule = true
                    }

                for bad in
                    [
                        { capsule with Radius = 2e37f }
                        { capsule with Offset = Vector3(1e20f) }
                        { capsule with Tail = Vector3(-1e20f) }
                    ] do
                    rejectRig (springModel bones [| spring |] [| [| bad |] |])
            }
            test "VRM 0.x sphere contacts the negative Z front only and only in the requested group" {
                let imported = (load (fixture json)).Rig.Springs
                let sphere = imported.ColliderGroups[0][0]

                let height z groups =
                    let bones =
                        [|
                            Bone.simple "head" (Vector3(-22.5f, 26.f, z)) -1
                            Bone.simple "collider" Vector3.Zero -1
                            Bone.simple "tip" (Vector3(-12.5f, 26.f, z)) 0
                        |]

                    let spring =
                        { chain [| 0; 2 |] with
                            ColliderGroups = groups
                        }

                    let far = { sphere with Offset = Vector3.Zero }
                    let model = springModel bones [| spring |] [| [| sphere |]; [| far |] |]
                    (position model (firstStep model) 2).Y

                Expect.isGreaterThan (height -37.5f [| 0 |]) 27.4f "front contact"
                close (height 37.5f [| 0 |]) 26.f
                close (height -37.5f [| 1 |]) 26.f
                close (height -37.5f [||]) 26.f
            }
            test "authored enables VRM Verlet at 60 Hz and None keeps the primary pose" {
                let model = strap 1
                let disabled = StageRenderer.createAnimator model None
                let active = StageRenderer.createAnimator model (Some "authored")
                let rest = snapshot disabled 0.
                Expect.equal (snapshot active 0.) rest "initialized at rest"
                Expect.equal (snapshot active (1. / 120.)) rest "no half step"
                let pose = atTime active (1. / 60.)
                let expected = Vector3.Normalize(Vector3(1.f + 3.75f / 60.f, -12.5f / 60.f, 0.f))
                close (Vector3.Distance(position model pose 1, expected)) 0.f
                Expect.equal (snapshot disabled (1. / 60.)) rest "disabled"
                Expect.equal (snapshot disabled 0.25) rest "static capture"
            }
            test "explicit JSON still uses 120 Hz acceleration and rejects colliders on driven bones" {
                use tmp = new TempDir()
                let model = strap 1

                let profile colliders =
                    tmp.Write
                        "motion.json"
                        $"""{{
                            "modelSha256":"{model.SourceSha256.Value}",
                            "springs":[{{"bone":0,"name":"link0","tip":[1,0,0],"stiffness":1,"damping":5,
                                         "gravity":[0,0,72],"radius":0,"maxAngle":1}}],
                            "colliders":[{colliders}]
                        }}"""

                let active = StageRenderer.createAnimator model (Some(profile ""))
                atTime active 0. |> ignore
                let tip = position model (atTime active (1. / 120.)) 1
                close tip.Y 0.f
                close tip.Z (Vector3.Normalize(Vector3(1.f, 0.f, 72.f / 14400.f))).Z

                let collider =
                    """{"bone":1,"name":"link1","start":[0,0,0],"end":[0,1,0],"radius":0.2}"""

                Expect.isError (SecondaryMotion.tryLoad model (profile collider)) "JSON disallows moving colliders"
            }
            test "ancestor center follows VMD locomotion and other center references use world space" {
                let bones =
                    [|
                        Bone.simple "center" Vector3.Zero -1
                        Bone.simple "root" Vector3.Zero 0
                        Bone.simple "tip" Vector3.UnitX 1
                    |]

                let key frame y : Vmd.BoneKeyframe =
                    {
                        Frame = frame
                        Translation = Vector3(0.f, y, 0.f)
                        Rotation = Quaternion.Identity
                        CurveLo = 0UL
                        CurveHi = 0UL
                    }

                let clip: Vmd.Clip =
                    {
                        ModelName = ""
                        MaxFrame = 30
                        BoneTracks =
                            [|
                                {
                                    Bone = 0
                                    Keys = [| key 0 0.f; key 1 2.f |]
                                }
                            |]
                        MorphTracks = [||]
                    }

                let moved center =
                    let spring =
                        { chain [| 1; 2 |] with
                            Center = center
                        }

                    let m = springModel bones [| spring |] [||]

                    let animator =
                        Animator.Evaluator(m, motion = SecondaryMotion.fromModel m, vmd = clip)

                    atTime animator 0. |> ignore
                    let y = (position m (atTime animator (1. / 30.)) 2).Y
                    close (position m (atTime animator 0.5) 2).Y 2.f
                    y

                close (moved (Some 0)) 2.f
                let world = moved None
                Expect.isLessThan world 1.5f "world-space inertia"
                close (moved (Some 2)) world
                close (moved (Some 99)) world
            }
            test "VRM solver rejects malformed rigs and skips coincident joints without losing children" {
                let bones =
                    [|
                        Bone.simple "root" Vector3.Zero -1
                        Bone.simple "coincident" Vector3.Zero 0
                        Bone.simple "tip" Vector3.UnitX 1
                    |]

                let spring = chain [| 0; 1; 2 |]

                let reject candidate =
                    let m = springModel bones [| candidate |] [||]
                    rejectRig m

                    Expect.throwsT<ArgumentException>
                        (fun () -> StageRenderer.createAnimator m (Some "authored") |> ignore)
                        "invalid spring"

                reject (chain [| 1 |])
                reject (chain [| 0; 2 |])
                reject (chain [| 1; -1 |])
                reject { spring with ColliderGroups = [| 1 |] }

                for bad in
                    [
                        { joint 0 with DragForce = 1.1f }
                        { joint 0 with HitRadius = -1.f }
                        { joint 0 with Stiffness = Single.NaN }
                        { joint 0 with
                            GravityPower = Single.PositiveInfinity
                        }
                        { joint 0 with
                            GravityDir = Vector3(Single.NaN)
                        }
                    ] do
                    reject
                        { spring with
                            Joints = [| bad; joint 1 |]
                        }

                let valid =
                    { spring with
                        Joints = [| joint 0; { joint 1 with GravityPower = 12.5f }; joint 2 |]
                    }

                let model = springModel bones [| valid |] [||]
                let pose = firstStep model
                Expect.equal pose.Matrices[0] Matrix4x4.Identity "zero-length joint remains passive"
                Expect.isLessThan (position model pose 2).Y -0.1f "child is still simulated"
            }
            test "VRM rejects overlapping drivers even when a claimed segment has zero length" {
                let bones = (strap 3).Bones
                let root = chain [| 0; 1; 2 |]
                let overlap = chain [| 1; 2; 3 |]
                rejectRig (springModel bones [| root; root |] [||])
                rejectRig (springModel bones [| root; overlap |] [||])

                bones[2] <-
                    { bones[2] with
                        Position = bones[1].Position
                    }

                rejectRig (springModel bones [| root; overlap |] [||])
            }
            test "VRM descendant collider cycles keep child chains attached to the rotated parent" {
                for depth in [ 1; 2 ] do
                    let bones = (strap (depth + 1)).Bones

                    let parent =
                        { chain [| 0; 1 |] with
                            ColliderGroups = [| 0 |]
                        }

                    let children =
                        [|
                            for i = depth downto 1 do
                                chain [| i; i + 1 |]
                        |]
                    // The descendant's primary pose puts the sphere just above the parent's tip.
                    let sphere =
                        {
                            Node = depth
                            Offset = Vector3(1.f - float32 depth, 0.1f, 0.f)
                            Tail = Vector3.Zero
                            Radius = 0.4f
                            IsCapsule = false
                        }

                    let model =
                        springModel bones (Array.append children [| parent |]) [| [| sphere |] |]

                    let animator = StageRenderer.createAnimator model (Some "authored")
                    atTime animator 0. |> ignore

                    for tick = 1 to 3 do
                        let pose = atTime animator (float tick / 60.)

                        let tip i =
                            Vector3.Transform(bones[i + 1].Position, pose.Matrices[i])

                        Expect.isLessThan (tip 0).Y -0.2f "contact rotated the parent"

                        for i = 1 to depth do
                            close (Vector3.Distance(position model pose i, tip (i - 1))) 0.f
            }
            test "VRM subframes preserve the rest direction at the root and validate world-space tips" {
                let bones =
                    [|
                        Bone.simple "center" Vector3.Zero -1
                        Bone.simple "root" Vector3.Zero 0
                        Bone.simple "tip" (2.f * Vector3.UnitX) 1
                    |]

                let spring =
                    { chain [| 1; 2 |] with
                        Center = Some 0
                    }

                let model = springModel bones [| spring |] [||]

                let solver =
                    SecondaryMotion.Solver(model, SecondaryMotion.fromModel model, [| 0; 1; 2 |])

                let skin = Array.zeroCreate<Matrix4x4> bones.Length

                let evaluate time center (root: Vector3) =
                    let locals =
                        [|
                            center
                            Matrix4x4.CreateTranslation root
                            Matrix4x4.CreateTranslation bones[2].Position
                        |]

                    let world = [| center; locals[1] * center; locals[2] * locals[1] * center |]
                    solver.Evaluate({ Scene.initial with Time = time }, fun _ -> struct (locals, world, skin))
                    Vector3.TransformNormal(Vector3.UnitX, skin[1])

                evaluate 0. Matrix4x4.Identity Vector3.Zero |> ignore
                let coincident = evaluate 0.003 Matrix4x4.Identity bones[2].Position
                Expect.equal coincident Vector3.UnitX "root moved onto the cached tip"
                let distant = evaluate 0.006 Matrix4x4.Identity (1e20f * Vector3.UnitY)
                close (Vector3.Distance(distant, -Vector3.UnitY)) 0.f

                Expect.throwsT<InvalidOperationException>
                    (fun () -> evaluate 0.009 (Matrix4x4.CreateScale(2e38f, 1.f, 1.f)) Vector3.Zero |> ignore)
                    "finite center-space tip overflows in world space"
            }
            test "VRM replays bit-for-bit across subframes, catch-up, seeks and explicit resets" {
                let model = strap 8

                let create () =
                    StageRenderer.createAnimator model (Some "authored")

                let animator = create ()
                let rest = snapshot animator 0.
                let times = [| 0.; 0.007; 0.02; 0.02; 0.1; 0.35; 0.36; 0.127; 0.21; 0.55; 0.57 |]
                let replay a = Array.map (snapshot a) times
                let frames = replay animator
                Expect.equal frames (replay (create ())) "independent buffers and identical bytes"
                Expect.equal frames[2] frames[3] "same timestamp"
                Expect.notEqual frames[5] rest "0.25 s still simulates"
                Expect.equal frames[7] rest "backward seek"
                Expect.equal frames[9] rest "forward discontinuity"
                animator.Reset()
                Expect.equal (snapshot animator 0.58) rest "explicit reset"
                let full = create ()
                let catchUp = create ()
                snapshot catchUp 0. |> ignore

                for i = 0 to 14 do
                    atTime full (float i / 60.) |> ignore

                Expect.equal (snapshot catchUp 0.25) (snapshot full 0.25) "15 fixed steps"
            }
            test "tail sees the current simulated wing and passive wing descendants regardless of source order" {
                // Wing direction after one step is (0.8, -0.6, 0). Only the moved collider
                // touches the tail at (0.8, -0.5, 0).
                let bones =
                    [|
                        Bone.simple "tail" (Vector3(-0.2f, -0.5f, 0.f)) -1
                        Bone.simple "tailTip" (Vector3(0.8f, -0.5f, 0.f)) 0
                        Bone.simple "wing" Vector3.Zero -1
                        Bone.simple "wingTip" Vector3.UnitX 2
                        Bone.simple "mount" Vector3.UnitX 3
                        Bone.simple "otherWing" (Vector3(10.f, 0.f, 0.f)) -1
                        Bone.simple "otherTip" (Vector3(11.f, 0.f, 0.f)) 5
                    |]

                let tail =
                    { chain [| 0; 1 |] with
                        Joints = [| { joint 0 with HitRadius = 0.05f }; joint 1 |]
                        ColliderGroups = [| 0 |]
                    }

                let wing =
                    { chain [| 2; 3 |] with
                        Joints = [| { joint 2 with GravityPower = 45.f }; joint 3 |]
                    }

                let contact node capsule chains =
                    let offset = if node = 2 then Vector3.UnitX else Vector3.Zero
                    let half = if capsule then Vector3.UnitZ else Vector3.Zero

                    let collider =
                        {
                            Node = node
                            Offset = offset - half
                            Tail = offset + half
                            Radius = 0.2f
                            IsCapsule = capsule
                        }

                    let m = springModel bones chains [| [| collider |] |]
                    let pose = firstStep m
                    (position m pose 1).Y

                for node in [ 2; 4 ] do
                    for capsule in [ false; true ] do
                        let y = contact node capsule [| tail; wing |]
                        Expect.isGreaterThan y -0.36f "wing solved before tail, including hit radius"
                        close (contact node capsule [| wing; tail |]) y
                        close (contact node capsule [| tail |]) -0.5f

                // A cycle between the wings should not cause the earlier tail to run first.
                let wings =
                    [|
                        tail
                        { wing with ColliderGroups = [| 1 |] }
                        { chain [| 5; 6 |] with
                            ColliderGroups = [| 0 |]
                        }
                    |]

                let sphere node =
                    {
                        Node = node
                        Offset = Vector3.UnitX
                        Tail = Vector3.Zero
                        IsCapsule = false
                        Radius = 0.2f
                    }

                let m = springModel bones wings [| [| sphere 2 |]; [| sphere 5 |] |]
                close (position m (firstStep m) 1).Y (contact 2 false [| tail; wing |])
            }
            test "damped horizontal straps fall smoothly and preserve every length for 120 ticks" {
                for count in [ 11; 35 ] do
                    let model = strap count
                    let animator = StageRenderer.createAnimator model (Some "authored")
                    let mutable lastY = 0.f

                    for i = 0 to 120 do
                        let pose = atTime animator (float i / 60.)
                        let p = position model pose

                        for j = 1 to count do
                            close (Vector3.Distance(p (j - 1), p j)) 1.f
                            close (pose.Matrices[j].GetDeterminant()) 1.f

                        let y = (p count).Y
                        Expect.isLessThan (abs (lastY - y)) 0.5f "bounded displacement"
                        Expect.isLessThan (y - lastY) 0.02f "no rebound"
                        lastY <- y

                    Expect.isLessThan lastY -8.f "falls under gravity"
            }
            test "semantic gaze selects just one driver and procedural arms compensate only flat rest poses" {
                let m = load (fixture json)

                let state =
                    { Scene.initial with
                        Gaze = Vector2(0.f, 0.8f)
                    }

                let expression = Animator.Evaluator(m).Evaluate state

                let bone =
                    Animator
                        .Evaluator(
                            { m with
                                Rig = { m.Rig with Gaze = GazeMode.Bone }
                            }
                        )
                        .Evaluate
                        state

                close expression.MorphWeights[3] 0.8f
                close expression.MorphWeights[0] 0.8f
                close bone.MorphWeights[3] 0.f
                Expect.equal expression.Matrices[2].M22 expression.Matrices[1].M22 "eyes inherit head only"
                Expect.notEqual bone.Matrices[2].M22 bone.Matrices[1].M22 "bone gaze"

                let arms degrees =
                    let a = degrees * MathF.PI / 180.f

                    let bones =
                        [|
                            Bone.simple "左腕" Vector3.Zero -1
                            Bone.simple "左ひじ" (Vector3(cos a, -sin a, 0.f)) 0
                            Bone.simple "右腕" Vector3.Zero -1
                            Bone.simple "右ひじ" (Vector3(-cos a, -sin a, 0.f)) 2
                        |]

                    { m with
                        Bones = bones
                        Rig = RigBindings.pmx bones [||]
                        Morphs = [||]
                    }

                let flat = arms 0.f

                let drop (model: Model) =
                    let pose = Animator.Evaluator(model).Evaluate Scene.initial

                    for i in [ 0; 2 ] do
                        let elbow = Vector3.Transform(model.Bones[i + 1].Position, pose.Matrices[i])
                        Expect.isLessThan elbow.Y -0.97f "relaxed arms"

                    pose.Matrices[0]

                drop flat |> ignore
                let baseline = drop (arms 38.f)

                for a in [ 34.f; 43.f ] do
                    Expect.equal (drop (arms a)) baseline "PMX A pose unchanged"

                let clip: Vmd.Clip =
                    {
                        ModelName = ""
                        MaxFrame = 1
                        MorphTracks = [||]
                        BoneTracks =
                            [|
                                {
                                    Bone = 0
                                    Keys =
                                        [|
                                            {
                                                Frame = 0
                                                Rotation = Quaternion.Identity
                                                Translation = Vector3.Zero
                                                CurveLo = 0UL
                                                CurveHi = 0UL
                                            }
                                        |]
                                }
                            |]
                    }

                Expect.equal
                    (Animator.Evaluator(flat, vmd = clip).Evaluate Scene.initial).Matrices[0]
                    Matrix4x4.Identity
                    "VMD owns the arms"
            }
            testSequenced
            <| test "GPU MToon preserves signed shade shifts and the full ramp width" {
                // Perpendicular to the fixture's (1, 0, -1) light. Isolate the Studio diffuse ramp.
                let pixels =
                    renderWith (Vector3(-1.f, 0.f, -1.f)) (Some 0.f) 0 0 (fun quad ->
                        let tile x mode =
                            quad x 64.f 32.f 40.f 0.f Vector4.One -1 mode "generic"

                        tile 48.f (ramp "0,0,0" -0.2f 0.9f)
                        tile 128.f (ramp "0,0,0" -0.25f 0.6f)
                        tile 208.f (ramp "0,0,0" 0.5f 0.9f))

                let lit = redChannel (pixels 48 64)
                let middle = redChannel (pixels 128 64)
                let shade = redChannel (pixels 208 64)
                Expect.isGreaterThan lit 200 "negative shift lights the surface at N.L = 0"
                Expect.isLessThan shade 120 "positive shift keeps it in shade"
                Expect.isGreaterThan middle (shade + 40) "inside the [-0.25, 0.25] ramp"
                Expect.isLessThan middle (lit - 20) "the midpoint has not saturated"
            }
            testSequenced
            <| test "GPU Studio MToon face and hair keep authored shade color in cast shadows" {
                // Isolate the authored side of the Studio blend with a green shadow tint.
                let pixels =
                    renderWith (-Vector3.UnitZ) (Some 1.f) 1 0 (fun quad ->
                        // Keep both receivers lit even where the face profile smooths normals.
                        let mode = ramp "0,1,0" -1.f 1.f
                        let red = Vector4(1.f, 0.f, 0.f, 1.f)
                        quad 128.f 32.f 104.f 28.f 0.f red -1 mode "face"
                        quad 128.f 96.f 104.f 28.f 0.f red -1 mode "hair"
                        quad 140.f 64.f 6.f 60.f -0.5f Vector4.One -1 mode "generic")

                for y in [ 32; 96 ] do
                    let lit = pixels 60 y
                    let shadow = [ 95..130 ] |> List.map (fun x -> pixels x y) |> List.minBy redChannel
                    Expect.isGreaterThan (redChannel lit) 200 "lit albedo"
                    Expect.isLessThan (redChannel shadow) (redChannel lit - 100) "occluded red channel"
                    Expect.isGreaterThan (greenChannel shadow) 180 "authored green shadow"
            }
            testSequenced
            <| test "GPU policies preserve identity, cutoff, queue order and depth across both blend alpha ranges" {
                let pixels =
                    render 0 0 (fun quad ->
                        let tile column row z color texture mode =
                            quad
                                (16.f + float32 column * 32.f)
                                (32.f + float32 row * 64.f)
                                12.f
                                14.f
                                z
                                color
                                texture
                                mode
                                "generic"

                        let red a = Vector4(1.f, 0.f, 0.f, a)
                        let green = Vector4(0.f, 1.f, 0.f, 1.f)
                        let blue = Vector4(0.f, 0.f, 1.f, 1.f)
                        let mode policy queue = surface policy queue true
                        tile 0 0 0.f (red 1.f) -1 MaterialSurface.PmxInferred
                        tile 1 0 0.f (red 0.f) 0 (mode AlphaPolicy.Opaque 2000)
                        tile 2 0 0.f (red 0.35f) -1 (mode (AlphaPolicy.Mask 0.4f) 2450)
                        tile 3 0 0.f (red 0.35f) -1 (mode (AlphaPolicy.Mask 0.35f) 2450)
                        tile 4 0 0.f (red 0.1f) -1 (mode (AlphaPolicy.Mask 0.05f) 2450)
                        tile 5 0 0.f (red 0.1f) -1 (mode AlphaPolicy.Blend 3000)

                        let front =
                            match mode AlphaPolicy.Opaque 2000 with
                            | MaterialSurface.AuthoredMToon a ->
                                MaterialSurface.AuthoredMToon { a with CullMode = CullMode.Front }
                            | MaterialSurface.PmxInferred -> failtest "MToon"

                        tile 6 0 0.f (red 1.f) -1 front
                        tile 7 0 0.f (red 1.f) -1 (mode AlphaPolicy.Blend 3000)

                        for column, alpha in [ 0, 0.5f; 1, 1.f; 2, 0.f ] do
                            tile column 1 0.3f blue -1 (mode AlphaPolicy.Opaque 2000)
                            tile column 1 -0.2f (red alpha) -1 (mode AlphaPolicy.BlendWithDepth 2501)
                            tile column 1 0.f green -1 (mode AlphaPolicy.Blend 3000)
                        // The farther quad wins color despite being submitted first. Picking still sees the nearer quad.
                        tile 3 1 0.f green -1 (mode AlphaPolicy.Blend 3010)
                        tile 3 1 -0.2f (red 1.f) -1 (mode AlphaPolicy.Blend 3000)
                        tile 4 1 -0.2f (red 1.f) -1 (mode AlphaPolicy.Blend 3000)
                        tile 4 1 0.f green -1 (mode AlphaPolicy.Blend 3000)
                        tile 5 1 0.f green -1 (mode AlphaPolicy.BlendWithDepth 2502)
                        tile 5 1 -0.2f (red 0.5f) -1 (mode AlphaPolicy.BlendWithDepth 2501)
                        tile 6 1 0.f green -1 (mode AlphaPolicy.Blend 3010)
                        tile 6 1 -0.2f (red 0.5f) -1 (mode AlphaPolicy.Blend 3000))

                let sample i j = pixels (16 + 32 * i) (32 + 64 * j)

                for i, id in [ 0, 1; 1, 2; 2, 0; 3, 4; 4, 5; 5, 0; 6, 0; 7, 8 ] do
                    Expect.equal (materialId (sample i 0)) id $"top row {i}"

                Expect.isGreaterThan (redChannel (sample 0 0)) 140 "inferred solid"
                Expect.isGreaterThan (redChannel (sample 1 0)) 140 "opaque ignores zero texture alpha"
                Expect.equal (redChannel (sample 2 0)) 0 "mask rejected"
                Expect.isGreaterThan (redChannel (sample 3 0)) 140 "mask at cutoff writes full coverage"
                Expect.isGreaterThan (redChannel (sample 7 0)) 140 "blend retains alpha one"

                for i in [ 0; 1; 5 ] do
                    let word = sample i 1
                    Expect.isGreaterThan (redChannel word) 90 "depth writer remains visible"
                    Expect.isLessThan (greenChannel word) 60 "later, farther layer fails depth"

                Expect.isGreaterThan (blueChannel (sample 0 1)) 90 "partial depth blend keeps underlying blue"
                Expect.isLessThan (blueChannel (sample 1 1)) 60 "alpha one covers underlying blue"

                for i in [ 2; 3; 4; 6 ] do
                    let word = sample i 1
                    Expect.isGreaterThan (greenChannel word) 140 "discard or no depth write"

                    Expect.isGreaterThan
                        (greenChannel word)
                        (redChannel word + 100)
                        "stable queue ordering after tone mapping"

                Expect.equal (materialId (sample 3 1)) 19 "independent nearest pick with original index"
            }
            testSequenced
            <| test "GPU Blend overlays cast no shadow-map blockers" {
                let image policy =
                    render 1 0 (fun quad ->
                        quad 128.f 64.f 104.f 56.f 0.f Vector4.One -1 (surface AlphaPolicy.Opaque 2000 true) "generic"

                        quad
                            140.f
                            64.f
                            6.f
                            30.f
                            -0.5f
                            (Vector4(1.f, 0.f, 0.f, 0.75f))
                            -1
                            (surface policy 3000 true)
                            "generic")

                let blend = image AlphaPolicy.Blend
                let blocker = image AlphaPolicy.BlendWithDepth

                let darkest image =
                    [ 95..130 ] |> List.map (fun x -> redChannel (image x 64)) |> List.min

                Expect.isGreaterThan
                    (darkest blend)
                    (darkest blocker + 50)
                    "shadow on receiver only for depth-writing overlay"

                Expect.equal (materialId (blend 140 64)) 2 "overlay still visible to picking"
            }
            testSequenced
            <| test "GPU authored compositing suppresses spatial hair shadows for face, skin and eyes" {
                let image authored hairShadow =
                    render 0 hairShadow (fun quad ->
                        let mode = surface AlphaPolicy.Opaque 2000 authored

                        for y, role in [ 24.f, "face"; 64.f, "skin"; 104.f, "eye" ] do
                            quad 128.f y 72.f 18.f 0.f Vector4.One -1 mode role

                        quad 148.f 64.f 20.f 62.f -0.3f Vector4.One -1 mode "hair")

                let off = image false 0
                let fallback = image false 2
                let authored = image true 2

                for y in [ 24; 64; 104 ] do
                    let pixel = off 127 y
                    Expect.equal (authored 127 y) pixel "no fallback on authored receivers"

                    Expect.isLessThan
                        (greenChannel (fallback 127 y))
                        (greenChannel pixel - 5)
                        "positive control has a hair shadow"
            }
        ]
