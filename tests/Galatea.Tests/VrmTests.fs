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
    {"shader":"VRM/MToon","renderQueue":-1,"textureProperties":{"_MainTex":0,"_OutlineWidthTexture":0,"_ShadeTexture":1},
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
                MatcapFactor = 0.f
                Outline = OutlineMode.None
                OutlineMixed = false
                AuthoredCompositing = compositing
            }

let private ramp (shift: float32) (toony: float32) =
    let source =
        json
            .Replace(
                """"_BlendMode":3,"_CullMode":1,"_ShadeShift":0.2,"_ShadeToony":0.75""",
                FormattableString.Invariant(
                    $""""_BlendMode":0,"_CullMode":2,"_ShadeShift":{shift},"_ShadeToony":{toony}"""
                )
            )
            .Replace(""""_ShadeColor":[0.5,1,1,1]""", """"_ShadeColor":[0,1,0,1]""")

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

    use renderer = new StageRenderer.Renderer(m, gpu = "cpu", materialProfile = profile)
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

let tests =
    testList
        "unit.vrm"
        [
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
                    Expect.equal a.CullMode CullMode.Front "front cull"
                    Expect.equal a.RenderQueue 2501 "default queue"
                    close a.ShadeColor.X 0.214041f
                    close m.Materials[0].Diffuse.X 0.5f
                    close a.ShadeShift -0.3f
                    close a.ShadeToony 0.9f
                    Expect.isTrue (a.AuthoredCompositing && a.OutlineMixed) "authored compositing"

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
            test "outline-only masks stay on the CPU and opaque-only sources flatten alpha in place" {
                let maskOnly = load (fixture (json.Replace("\"_MainTex\":0", "\"_MainTex\":-1")))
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
            test "GPU MToon preserves signed shade shifts and the full ramp width" {
                // Perpendicular to the fixture's (1, 0, -1) light. Isolate the Studio diffuse ramp.
                let pixels =
                    renderWith (Vector3(-1.f, 0.f, -1.f)) (Some 0.f) 0 0 (fun quad ->
                        let tile x mode =
                            quad x 64.f 32.f 40.f 0.f Vector4.One -1 mode "generic"

                        tile 48.f (ramp -0.2f 0.9f)
                        tile 128.f (ramp -0.25f 0.6f)
                        tile 208.f (ramp 0.5f 0.9f))

                let lit = redChannel (pixels 48 64)
                let middle = redChannel (pixels 128 64)
                let shade = redChannel (pixels 208 64)
                Expect.isGreaterThan lit 200 "negative shift lights the surface at N.L = 0"
                Expect.isLessThan shade 120 "positive shift keeps it in shade"
                Expect.isGreaterThan middle (shade + 40) "inside the [-0.25, 0.25] ramp"
                Expect.isLessThan middle (lit - 20) "the midpoint has not saturated"
            }
            test "GPU Studio MToon face and hair keep authored shade color in cast shadows" {
                // Isolate the authored side of the Studio blend with a green shadow tint.
                let pixels =
                    renderWith (-Vector3.UnitZ) (Some 1.f) 1 0 (fun quad ->
                        // Keep both receivers lit even where the face profile smooths normals.
                        let mode = ramp -1.f 1.f
                        quad 128.f 32.f 104.f 28.f 0.f Vector4.One -1 mode "face"
                        quad 128.f 96.f 104.f 28.f 0.f Vector4.One -1 mode "hair"
                        quad 140.f 64.f 6.f 60.f -0.5f Vector4.One -1 mode "generic")

                for y in [ 32; 96 ] do
                    let lit = pixels 60 y
                    let shadow = [ 95..130 ] |> List.map (fun x -> pixels x y) |> List.minBy redChannel
                    Expect.isGreaterThan (redChannel lit) 200 "lit albedo"
                    Expect.isLessThan (redChannel shadow) (redChannel lit - 100) "occluded red channel"
                    Expect.isGreaterThan (greenChannel shadow) 180 "authored green shadow"
            }
            test "GPU policies preserve identity, cutoff, queue order and depth across both blend alpha ranges" {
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
            test "GPU Blend overlays cast no shadow-map blockers" {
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
            test "GPU authored compositing suppresses spatial hair shadows for face, skin and eyes" {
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
