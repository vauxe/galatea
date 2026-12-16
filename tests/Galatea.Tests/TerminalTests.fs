module Galatea.Tests.TerminalTests

open System
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tests.EngineFixture

[<DllImport("galatea-avatar-gpu")>]
extern int private avatar_gpu_target_size(
    int width,
    int height,
    int requested,
    int software,
    uint64 fixedBytes,
    uint32 maxDimension,
    uint64 maxBinding,
    int& targetWidth,
    int& targetHeight
)

let private portraitModel () =
    let bones =
        [|
            Bone.simple "Spine" Vector3.Zero -1
            Bone.simple "mixamorig:Head" (Vector3(0.f, 8.5f, 0.f)) 0
            Bone.simple "eye.L" (Vector3(-0.2f, 8.9f, -0.2f)) 1
            Bone.simple "eye.R" (Vector3(0.2f, 8.9f, -0.2f)) 1
            Bone.simple "strand" (Vector3(0.f, 9.f, 0.f)) 1
        |]

    let vertices = ResizeArray<Vertex>()
    let front = -Vector3.UnitZ
    let pale = Vector4(0.89f, 0.91f, 0.97f, 1.f)
    let dark = Vector4(0.14f, 0.10f, 0.08f, 1.f)

    let part bone normal color width bottom top near far =
        let first = vertices.Count

        for x, y, z in [ -width, bottom, near; width, bottom, near; 0.f, top, far ] do
            vertices.Add
                {
                    Position = Vector3(x, 8.9f + y, z)
                    Normal = normal
                    UV = Vector2.Zero
                    Bones = [| bone |]
                    Weights = [| 1.f |]
                    Sdef = None
                    EdgeScale = 1.f
                }

        {
            Name = string first
            Diffuse = color
            Texture = -1
            Specular = Vector3.Zero
            Shininess = 0.f
            Ambient = Vector3.Zero
            SphereTexture = -1
            SphereMode = 0
            ToonTexture = -1
            First = first
            Count = 3
            Surface = MaterialSurface.PmxInferred
            DoubleSided = false
            EdgeEnabled = true
            EdgeSize = 1.f
            EdgeColor = Vector4.UnitW
        }

    let materials =
        [|
            part 1 front (Vector4(0.75f, 0.64f, 0.64f, 1.f)) 0.5f -0.49f 0.65f -0.56f 0.06f
            part 1 front pale 0.5f -0.52f 0.69f -0.35f 0.17f
            part 1 Vector3.UnitZ pale 0.5f -0.52f 0.69f -0.35f 0.17f
            part 4 front pale 0.5f -0.52f 0.69f -0.35f 0.17f
            part 1 front dark 0.36f 0.09f 0.15f -0.45f -0.42f
            part 1 front dark 0.08f -0.07f -0.01f -0.16f -0.03f
            part 1 front (Vector4(0.7f, 0.7f, 0.7f, 0.22f)) 0.4f -0.1f 0.1f -0.52f -0.49f
            part 1 front (Vector4(0.4f, 0.4f, 0.4f, 1.f)) 0.4f -0.1f 0.1f -0.52f -0.49f
            part 2 front dark 0.1f -0.1f 0.1f -0.42f -0.38f
            part 1 front (Vector4(0.f, 0.f, 0.f, 0.4f)) 0.5f -0.42f 0.24f -0.56f 0.f
        |]

    let moved =
        [|
            for i in materials[4].First .. materials[8].First - 1 -> struct (i, Vector3.UnitY * 0.02f)
        |]

    {
        Name = "portrait"
        BindLayout = BindLayout.TranslationOnly
        SourceSha256 = Some(String('A', 64))
        Height = 10.f
        Bones = bones
        Rig = RigBindings.pmx bones [||]
        Portrait = PortraitRig.pmx bones 10.f
        Vertices = vertices.ToArray()
        Indices = Array.init vertices.Count id
        Textures = [||]
        Materials = materials
        Morphs =
            [|
                Morph.vertex "toggle" moved
                Morph.vertex "expression" [| struct (materials[9].First + 2, Vector3.UnitY * 0.01f) |]
            |]
        RigidBodies =
            [|
                { Unchecked.defaultof<RigidBody> with
                    Name = "spring"
                    Bone = 4
                    Mode = 1uy
                }
            |]
        Joints = [||]
    }

let tests =
    testList
        "unit.terminal"
        [
            test "cell widths agree with layout and overwriting a wide glyph clears both cells" {
                let buffer = CellBuffer(12, 2)
                let text = "a界e\u0301"
                Expect.equal (UiLayout.naturalWidth (Ui.text text)) 4 "grapheme width"
                Expect.equal (buffer.Write(0, 0, text, Style.Default)) 4 "write advance"
                Expect.equal buffer[1, 0].Width 2 "CJK lead"
                buffer.Write(2, 0, "x", Style.Default) |> ignore
                Expect.equal buffer[1, 0].Text " " "stale wide cell cleared"
                Expect.equal buffer[2, 0].Text "x" "replacement"
            }
            test "decoder buffers split keys, UTF8 and bracketed paste without executing pasted controls" {
                let decoder = InputDecoder()
                let feed (x: byte[]) = decoder.Feed(ReadOnlySpan x)
                Expect.isEmpty (feed "\u001b["B) "partial CSI"
                Expect.equal (feed "A"B) [ KeyInput(KeyPress.Of Key.Up) ] "arrow"
                let cjk = bytes "界"
                Expect.isEmpty (feed cjk[..0]) "partial scalar"
                Expect.equal (feed cjk[1..]) [ TextInput "界" ] "scalar"
                Expect.isEmpty (feed "\u001b[200~/exit\n\u001b[20"B) "split paste"
                Expect.equal (feed "1~"B) [ Paste "/exit\n" ] "literal"
            }
            test "embedded atlas round trips and malformed input fails" {
                let binary = AvatarAssets.read "avatar/shaders/glyphs.bin"
                let glyphs = GlyphAtlas.decode binary
                Expect.equal glyphs[0].Codepoint 32 "space"
                Expect.sequenceEqual (GlyphAtlas.encode glyphs) binary "packaged glyph bytes"
                Expect.throws (fun () -> GlyphAtlas.decode binary[..14] |> ignore) "truncated"
            }
            test "portrait lenses preserve projected framing and screen-plane pan" {
                let bounds = [| Vector3(-3.f, -5.f, -1.f); Vector3(3.f, 5.f, 1.f) |]

                let near actual expected =
                    Expect.isLessThan (abs (actual - expected)) 0.0001f "projection"

                for composition, degrees, fraction in
                    [
                        Composition.Full, 34.f, 0.f
                        Composition.UpperBody, 27.f, 0.5f
                        Composition.Close, 24.f, 0.4f
                    ] do
                    let state =
                        { Scene.initial with
                            Composition = composition
                        }

                    let projection = Camera.projectionY composition
                    near (2.f * atan (1.f / projection) * 180.f / MathF.PI) degrees

                    let framing state =
                        Camera.targetAndDistance Vector3.Zero 10.f bounds state 120 40 0.5f

                    let _, distance = framing state

                    if composition = Composition.Full then
                        near (5.f * projection / (distance - 1.f)) 0.9f
                        let _, narrow = Camera.targetAndDistance Vector3.Zero 10.f bounds state 40 40 0.5f
                        near (6.f * projection / (narrow - 1.f)) 0.9f
                    else
                        near (distance / projection) (10.f * fraction / 3.14f)

                    let orbit =
                        { state with
                            Zoom = 1.3f
                            Yaw = 0.4f
                            Pitch = -0.25f
                        }

                    let _, depth = framing orbit
                    let moved = Camera.pan Vector3.Zero 10.f bounds 120 40 7 -3 orbit
                    let right = Vector3(cos orbit.Yaw, 0.f, sin orbit.Yaw)

                    let up =
                        Vector3(sin orbit.Pitch * sin orbit.Yaw, cos orbit.Pitch, -sin orbit.Pitch * cos orbit.Yaw)

                    let rowsPerUnit = projection * 20.f / depth
                    near (-Vector3.Dot(moved.Pan, right) * rowsPerUnit * 2.f) 7.f
                    near (Vector3.Dot(moved.Pan, up) * rowsPerUnit) -3.f

            }
            test "avatar frame and material descriptors match the native stencil ABI" {
                let frame =
                    [|
                        GpuRaster.AvatarFrameDescriptor(ProjectionY = 4.5f, HeadUp = Vector3(1.f, 2.f, 3.f))
                    |]

                let words =
                    MemoryMarshal.Cast<GpuRaster.AvatarFrameDescriptor, float32>(frame.AsSpan())

                Expect.equal words.Length 22 "88-byte native descriptor"
                Expect.equal words[18] 4.5f "projection at byte 72"
                Expect.equal (Vector3(words.Slice(19, 3))) (Vector3(1.f, 2.f, 3.f)) "HeadUp at byte 76"

                let material =
                    [|
                        { Unchecked.defaultof<GpuRaster.AvatarMaterialDesc> with
                            Region = MaterialProfile.regionCode MaterialProfile.DrawRegion.FrontFringe
                            FringeCount = 12
                            AlphaPolicy = 4
                            AlphaCutoff = 0.25f
                            CullMode = 2
                            RenderQueue = 2501
                            ShadeColor = Vector3.One
                            ShadeShift = -0.1f
                            ShadeToony = 0.9f
                            MatcapFactor = Vector3(0.7f, 0.6f, 0.5f)
                            AuthoredShading = 1
                            AuthoredCompositing = 1
                            OutlineMode = 3
                            OutlineWidth = 0.005f
                            OutlineLightingMix = 0.25f
                        }
                    |]

                let fields =
                    MemoryMarshal.Cast<GpuRaster.AvatarMaterialDesc, int>(material.AsSpan())

                Expect.equal fields.Length 85 "340-byte material descriptor"
                Expect.equal fields[66] 4 "region at byte 264"
                Expect.equal fields[67] 12 "fringe index count at byte 268"
                let bits = BitConverter.SingleToInt32Bits

                Expect.sequenceEqual
                    (fields.Slice(68).ToArray())
                    [|
                        4
                        bits 0.25f
                        2
                        2501
                        bits 1.f
                        bits 1.f
                        bits 1.f
                        bits -0.1f
                        bits 0.9f
                        bits 0.7f
                        bits 0.6f
                        bits 0.5f
                        1
                        1
                        3
                        bits 0.005f
                        bits 0.25f
                    |]
                    "authoring fields from byte 272 through 339"

                let factors: GpuRaster.MaterialFactors array =
                    [|
                        {
                            Mul = Vector4(1.f)
                            Add = Vector4(2.f)
                            Color = Vector4(3.f)
                            Shade = Vector4(4.f)
                            Outline = Vector4(5.f)
                            Matcap = Vector4(6.f)
                            UvTransform = Vector4(7.f)
                        }
                    |]

                let vectors =
                    MemoryMarshal.Cast<GpuRaster.MaterialFactors, Vector4>(factors.AsSpan())

                Expect.sequenceEqual
                    (vectors.ToArray())
                    (Array.init 7 (fun i -> Vector4(float32 (i + 1))))
                    "112-byte material morph layout"
            }
            test "head axes preserve roll and remove scale and shear with a stable degenerate fallback" {
                let near actual expected =
                    Expect.isLessThan (Vector3.Distance(actual, expected)) 1e-5f "unit axis"

                let roll = Matrix4x4.CreateRotationZ(MathF.PI / 2.f)
                let mutable skew = Matrix4x4.CreateScale(1.f, 2.f, 3.f)
                skew.M23 <- 0.8f
                let struct (forward, up) = GpuRaster.headAxes (skew * roll)
                near forward -Vector3.UnitZ
                near up -Vector3.UnitX
                near (Vector3.Cross(forward, up)) Vector3.UnitY
                let struct (defaultForward, defaultUp) = GpuRaster.headAxes (Matrix4x4())
                near defaultForward -Vector3.UnitZ
                near defaultUp Vector3.UnitY

                let vertical =
                    Matrix4x4.CreateScale(1.f, 0.f, 1.f) * Matrix4x4.CreateRotationX(MathF.PI / 2.f)

                let struct (verticalForward, verticalUp) = GpuRaster.headAxes vertical
                near verticalForward Vector3.UnitY
                Expect.isLessThan (abs (Vector3.Dot(verticalForward, verticalUp))) 1e-5f "orthogonal at vertical"
                Expect.isLessThan (abs (verticalUp.Length() - 1.f)) 1e-5f "normalized at vertical"

                let rig =
                    {
                        PortraitLandmarks.Head = 1
                        PortraitLandmarks.LeftEye = 2
                        PortraitLandmarks.RightEye = 3
                        PortraitLandmarks.BothEyes = -1
                        PortraitLandmarks.EyeCenter = Vector3(0.f, 17.5f, 0.f)
                        PortraitLandmarks.HasTorso = true
                    }

                Expect.floatClose Accuracy.medium (float (GpuRaster.headRadius 20.0f 16.872f rig)) 1.90 "normal height"

                Expect.floatClose
                    Accuracy.medium
                    (float (GpuRaster.headRadius 26.22f 16.872f rig))
                    (float (0.628f * 3.3f))
                    "tall wings capped by eye anatomy"
            }
            test "native supersampling aligns fractional targets and refuses over-budget grids" {
                let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

                if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
                    skiptest "Build avatar-native to exercise native target sizing."

                let targetSize width height scale software fixedBytes dimension binding =
                    let mutable w, h = 0, 0

                    let status =
                        avatar_gpu_target_size (width, height, scale, software, fixedBytes, dimension, binding, &w, &h)

                    status, w, h

                let budget = 512UL * 1024UL * 1024UL
                let pixels = 960UL * 640UL
                let size = targetSize 960 640
                let available = size 2 0 (pixels * 20UL + pixels / 128UL * 40UL)
                Expect.equal (available 8192u budget) (1, 1896, 1264) "120 by 40 stays near 2x"
                Expect.equal (available 1603u budget) (1, 1600, 1064) "dimension and alignment"
                Expect.equal (available 8192u (pixels * 18UL)) (1, 1440, 960) "1.5x storage limit"
                Expect.equal (size 3 1 0UL 8192u budget) (1, 960, 640) "software always uses the grid"
                Expect.equal (size 1 0 0UL 8192u budget) (1, 960, 640) "respect the request"
                let fixedBytes = budget - pixels * 114UL
                Expect.equal (size 2 0 fixedBytes 8192u budget) (1, 960, 640) "exact frame budget"
                Expect.equal (size 2 0 (fixedBytes + 1UL) 8192u budget) (-1, 0, 0) "one byte over"
                Expect.equal (available 959u budget) (-1, 0, 0) "oversized grid"
                Expect.equal (available 8192u (pixels * 8UL - 1UL)) (-1, 0, 0) "oversized storage"

                let largePixels = 2048UL * 1280UL

                let large =
                    targetSize 2048 1280 2 0 (largePixels * 20UL + largePixels / 128UL * 40UL) 8192u

                Expect.equal (large budget) (1, 2048, 1280) "above the supersampling ceiling, keep the 1x grid"
                Expect.equal (large (2048UL * 1280UL * 8UL - 1UL)) (-1, 0, 0) "1x still needs storage"
            }
            test "rigid cheeks outrank scalp extent and accessory morphs do not enable brow bleed" {
                let model = portraitModel ()
                Expect.equal (Camera.faceAnchor model) model.Bones[1].Position "English head"
                let settings = MaterialProfile.load model None
                let parts = settings.Materials
                Expect.equal settings.Post[3] 0.f "character curve"

                for i in [ 0; 1 ] do
                    Expect.equal parts[i].Role MaterialProfile.Role.Face "warm and cool skin"
                    Expect.equal parts[i].Region MaterialProfile.DrawRegion.FaceReceiver "face stencil receiver"
                    Expect.equal parts[i].Anime[12] 0.f "no hair specular"
                    Expect.equal parts[i].Layers[2] 0.f "no clearcoat"

                Expect.equal parts[2].Role MaterialProfile.Role.Hair "rigid back-facing scalp"
                Expect.equal parts[3].Role MaterialProfile.Role.Hair "dynamic bangs"
                Expect.equal parts[4].SeeThrough 0.28f "animated brow"
                Expect.equal parts[4].Region MaterialProfile.DrawRegion.BrowOrLash "visible detail"

                for i in [ 5; 6; 7 ] do
                    Expect.equal parts[i].SeeThrough 0.f "collapsed frame, transparent lens, neutral lens"

                Expect.equal parts[8].Role MaterialProfile.Role.Eye "eye.L"
                Expect.equal parts[8].Region MaterialProfile.DrawRegion.EyeSurface "eye depth occluder"
                Expect.equal parts[9].Role MaterialProfile.Role.Generic "dark facial decal"
                Expect.equal parts[9].Region MaterialProfile.DrawRegion.Ordinary "translucent decal"

                let bones = Array.copy model.Bones
                bones[1] <- { bones[1] with Name = "joint" }

                let inferred =
                    MaterialProfile.load
                        { model with
                            Bones = bones
                            Portrait = PortraitRig.pmx bones model.Height
                        }
                        None

                Expect.equal inferred.Materials[1].Role MaterialProfile.Role.Face "shared parent of both eyes"

                bones[1] <- { bones[1] with EnglishName = "Head" }

                bones[2] <-
                    { bones[2] with
                        Name = "J2"
                        EnglishName = "Left Eye"
                        Parent = 0
                    }

                bones[3] <-
                    { bones[3] with
                        Name = "J3"
                        EnglishName = "Right Eye"
                    }

                let translated =
                    MaterialProfile.load
                        { model with
                            Bones = bones
                            Portrait = PortraitRig.pmx bones model.Height
                        }
                        None

                Expect.equal translated.Materials[0].Role MaterialProfile.Role.Face "secondary PMX bone names"
                Expect.equal translated.Materials[8].Role MaterialProfile.Role.Eye "secondary PMX eye"
            }
            test "fringe partition preserves PMX ranges and excludes hats headphones tails and alpha decals" {
                let model = portraitModel ()
                let strand = model.Materials[3]
                let vertices = ResizeArray<Vertex>(model.Vertices)
                let materials = ResizeArray<Material>(model.Materials)

                let triangle x y z =
                    for dx, dy in [ -0.04f, -0.04f; 0.f, 0.08f; 0.04f, -0.04f ] do
                        vertices.Add
                            { model.Vertices[strand.First] with
                                Position = Vector3(x + dx, 8.9f + y + dy, z)
                            }

                let part texture triangles =
                    let first = vertices.Count

                    for x, y, z in triangles do
                        triangle x y z

                    materials.Add
                        { strand with
                            Texture = texture
                            First = first
                            Count = vertices.Count - first
                        }

                let rear = 0.f, 0.1f, 0.35f
                let bang = 0.f, 0.1f, -0.42f
                let tail = 0.90f, 0.1f, -0.2f
                let crown = 0.f, 0.48f, -0.42f
                let first = vertices.Count
                let mixed = materials.Count
                part -1 [ rear; bang; tail; crown ]
                part -1 [ bang; crown ]
                part -1 [ crown ]
                part -1 [ 0.48f, 0.06f, -0.13f ]
                part -1 [ rear; tail ]
                part 0 [ bang ]

                let fixture =
                    { model with
                        Vertices = vertices.ToArray()
                        Materials = materials.ToArray()
                        Indices = Array.init vertices.Count id
                        Textures =
                            [|
                                {
                                    Width = 1
                                    Height = 1
                                    Rgba = [| 255uy; 255uy; 255uy; 72uy |]
                                }
                            |]
                    }

                let original = Array.copy fixture.Indices
                let profile = MaterialProfile.load fixture None
                let parts = profile.Materials
                Expect.equal parts.Length fixture.Materials.Length "no synthetic materials"
                Expect.equal (parts |> Array.map _.Index) [| 0 .. materials.Count - 1 |] "original material IDs"
                Expect.equal parts[mixed].Region MaterialProfile.DrawRegion.FrontFringe "mixed hair"
                Expect.equal parts[mixed].FringeCount 6 "fringe prefix counts indices"

                let spring =
                    { Unchecked.defaultof<SpringJoint> with
                        Node = 4
                    }

                let chain =
                    {
                        Joints =
                            [|
                                { spring with Node = -1 }
                                spring
                                { spring with
                                    Node = fixture.Bones.Length
                                }
                            |]
                        ColliderGroups = [||]
                        Center = None
                    }

                let springRig =
                    { fixture.Rig with
                        Springs =
                            {
                                Chains = [| chain |]
                                ColliderGroups = [||]
                            }
                    }

                let profileWithSprings bones =
                    MaterialProfile.load
                        { fixture with
                            Bones = bones
                            RigidBodies = [||]
                            Rig = springRig
                        }
                        None

                let vrm = profileWithSprings fixture.Bones
                Expect.equal vrm.Materials[3].Role MaterialProfile.Role.Hair "spring joint identifies dynamic hair"
                Expect.equal vrm.Materials[mixed].FringeCount 6 "spring membership permits fringe partition"

                let core = Array.copy fixture.Bones
                core[4] <- { core[4] with Name = "首" }

                Expect.equal
                    (profileWithSprings core).Materials[3].Role
                    MaterialProfile.Role.Face
                    "core spring excluded"

                Expect.equal parts[mixed + 1].Region MaterialProfile.DrawRegion.FrontFringe "all fringe"
                Expect.equal parts[mixed + 1].FringeCount 6 "entire material"

                for i in mixed + 2 .. parts.Length - 1 do
                    Expect.equal parts[i].Region MaterialProfile.DrawRegion.OtherHair "outside the opaque curtain"
                    Expect.equal parts[i].FringeCount 0 "no fringe mask"

                let expected = Array.copy original
                let order = [| 3; 4; 5; 9; 10; 11; 0; 1; 2; 6; 7; 8 |]
                Array.blit (order |> Array.map ((+) first)) 0 expected first order.Length
                Expect.sequenceEqual profile.UploadIndices expected "stable prefix, suffix, winding and adjacent ranges"
                Expect.sequenceEqual fixture.Indices original "CPU indices are unchanged"

                let prop =
                    MaterialProfile.load
                        { fixture with
                            Bones = [||]
                            Portrait = None
                        }
                        None

                Expect.isEmpty prop.Materials "no inferred regions without a rig"
                Expect.sequenceEqual prop.UploadIndices original "no partition without a rig"

                // Mixed hair + rigid side accessory bone in the same material excludes accessory triangles,
                // and a high crown ornament above the brow line stays OtherHair.
                let headsetBone =
                    { model.Bones[1] with
                        Name = "左HS"
                        EnglishName = "Headset.L"
                        Parent = 1
                        Position = Vector3(0.45f, 8.9f, -0.1f)
                    }

                let hsIdx = model.Bones.Length
                let mixedVerts = ResizeArray<Vertex>(model.Vertices)

                let addTri bone x y z =
                    for dx, dy in [ -0.04f, -0.04f; 0.f, 0.08f; 0.04f, -0.04f ] do
                        mixedVerts.Add
                            { model.Vertices[strand.First] with
                                Position = Vector3(x + dx, 8.9f + y + dy, z)
                                Bones = [| bone |]
                                Weights = [| 1.f |]
                            }

                let mStart = mixedVerts.Count
                addTri 4 0.f 0.1f -0.42f
                addTri hsIdx 0.45f 0.08f -0.30f

                let mixedHsMat =
                    { strand with
                        First = mStart
                        Count = 6
                    }

                let cStart = mixedVerts.Count
                addTri 4 0.f 0.25f -0.45f

                let flowerCrownMat =
                    { strand with
                        First = cStart
                        Count = 3
                    }

                let hsFixture =
                    { model with
                        Bones = Array.append model.Bones [| headsetBone |]
                        Vertices = mixedVerts.ToArray()
                        Indices = Array.init mixedVerts.Count id
                        Materials = Array.append model.Materials [| mixedHsMat; flowerCrownMat |]
                    }

                let hsProfile = MaterialProfile.load hsFixture None
                let hsMatIdx = model.Materials.Length

                Expect.equal
                    hsProfile.Materials[hsMatIdx].Region
                    MaterialProfile.DrawRegion.FrontFringe
                    "bangs remain fringe"

                Expect.equal
                    hsProfile.Materials[hsMatIdx].FringeCount
                    3
                    "rigid headset triangle excluded from fringe prefix"

                Expect.equal
                    hsProfile.Materials[hsMatIdx + 1].Region
                    MaterialProfile.DrawRegion.OtherHair
                    "high crown ornament excluded"

                // Floating 両目 control bone far above 頭 must not inflate eye center; linked eye bones take priority.
                let floatBones =
                    [|
                        model.Bones[0]
                        model.Bones[1]
                        { model.Bones[1] with
                            Name = "両目"
                            EnglishName = "Eyes"
                            Parent = 1
                            Position = Vector3(0.f, 10.5f, -0.2f)
                        }
                        { model.Bones[2] with
                            Name = "左目連動"
                            EnglishName = ""
                        }
                        { model.Bones[3] with
                            Name = "右目連動"
                            EnglishName = ""
                        }
                    |]

                let linkedRig = (PortraitRig.pmx floatBones model.Height).Value
                Expect.floatClose Accuracy.medium (float linkedRig.EyeCenter.Y) 8.9 "linked eyes override floating 両目"
                let fallbackRig = (PortraitRig.pmx floatBones[..2] model.Height).Value
                Expect.isLessThan fallbackRig.EyeCenter.Y 9.3f "floating 両目 ignored in fallback"
            }
            test "explicit profile derives draw regions without changing shading roles or the JSON schema" {
                use tmp = new TempDir()
                let model = portraitModel ()

                let fixture =
                    { model with
                        Materials = model.Materials[..4]
                        Indices = model.Indices[..14]
                    }

                let json =
                    $"""{{
                      "model":"portrait","modelSha256":"{String('A', 64)}",
                      "lighting":{{"direction":[0,1,0],"key":1,"fill":0,"rim":0,"shadow":0,"exposure":1}},
                      "materials":[
                        {{"index":4,"name":"12","role":"generic","seeThrough":true}},
                        {{"index":3,"name":"9","role":"hair"}},
                        {{"index":2,"name":"6","role":"metal"}},
                        {{"index":1,"name":"3","role":"eye"}},
                        {{"index":0,"name":"0","role":"face"}}
                      ]
                    }}"""

                let profile = MaterialProfile.load fixture (Some(tmp.Write "regions.json" json))
                let parts = profile.Materials
                Expect.equal parts[0].Region MaterialProfile.DrawRegion.FaceReceiver "face"
                Expect.equal parts[1].Region MaterialProfile.DrawRegion.EyeSurface "eye"
                Expect.equal parts[2].Region MaterialProfile.DrawRegion.Ordinary "accessory"
                Expect.equal parts[3].FringeCount 3 "geometry still selects bangs"
                Expect.equal parts[4].Role MaterialProfile.Role.Generic "independent shading role"
                Expect.equal parts[4].Region MaterialProfile.DrawRegion.BrowOrLash "explicit detail"
            }
            test "closed heads require skin tone or an upper-face morph to outrank pale short hair" {
                let model = portraitModel ()
                let warm, pale = model.Materials[0].Diffuse, model.Materials[1].Diffuse
                let first = model.Vertices.Length

                // A closed octahedron samples the blinking front vertex exactly 4 times in 24 indices.
                let faces =
                    [| 0; 2; 3; 0; 3; 4; 0; 4; 5; 0; 5; 2; 1; 3; 2; 1; 4; 3; 1; 5; 4; 1; 2; 5 |]
                    |> Array.map ((+) first)

                let vertex x y z =
                    { model.Vertices[0] with
                        Position = Vector3(x, 8.9f + y, z)
                        Normal = Vector3.Normalize(Vector3(x, y, z))
                    }

                let role color rear morphs =
                    let vertices =
                        [|
                            vertex 0.f 0.f -0.4f
                            vertex 0.f 0.f rear
                            vertex -0.4f 0.f -0.15f
                            vertex 0.f 0.6f 0.f
                            vertex 0.4f 0.f -0.15f
                            vertex 0.f -0.5f 0.f
                        |]

                    let head =
                        { model.Materials[0] with
                            Diffuse = color
                            First = model.Indices.Length
                            Count = faces.Length
                        }

                    let fixture =
                        { model with
                            Vertices = Array.append model.Vertices vertices
                            Indices = Array.append model.Indices faces
                            Materials = Array.append model.Materials [| head |]
                            Morphs = morphs
                        }

                    (MaterialProfile.load fixture None).Materials[model.Materials.Length].Role

                let blink = Morph.vertex "blink" [| struct (first, Vector3.UnitY * 0.02f) |]
                Expect.equal (role warm 0.46f [||]) MaterialProfile.Role.Face "warm closed head"
                Expect.equal (role pale 0.46f [||]) MaterialProfile.Role.Hair "pale rigid hair"
                Expect.equal (role pale 0.46f [| blink |]) MaterialProfile.Role.Face "pale head with a blink"
                Expect.equal (role warm 0.56f [||]) MaterialProfile.Role.Hair "beyond the relaxed rear limit"
            }
            test "behind-eye expression strips disable brow bleed and morph overlays avoid hair shading" {
                let model = portraitModel ()
                let first = model.Vertices.Length

                let makeTri offset y0 y1 z0 z1 color =
                    let pts =
                        [|
                            Vector3(-0.35f, 8.9f + y0, z0)
                            Vector3(0.35f, 8.9f + y0, z0)
                            Vector3(0.f, 8.9f + y1, z1)
                        |]

                    let verts =
                        pts
                        |> Array.map (fun p ->
                            { model.Vertices[0] with
                                Position = p
                                Normal = -Vector3.UnitZ
                            })

                    let mat =
                        { model.Materials[0] with
                            Diffuse = color
                            First = model.Indices.Length + offset
                            Count = 3
                        }

                    verts, mat

                let dark = Vector4(0.14f, 0.10f, 0.08f, 1.f)
                let frontVerts, frontMat = makeTri 0 0.02f 0.08f -0.45f -0.40f dark
                let belowVerts, belowMat = makeTri 3 -0.07f -0.03f -0.45f -0.40f dark
                let behindVerts, behindMat = makeTri 6 0.02f 0.08f -0.22f -0.14f dark

                let overlayVerts, overlayMat =
                    makeTri 9 -0.12f 0.55f -0.45f -0.15f (Vector4(0.82f, 0.84f, 0.90f, 0.55f))

                // Separate upper-face morphs ensure each strip hits upperMorphHits = 3 so every spatial gate is exercised.
                let upperMorph name start =
                    Morph.vertex name [| for idx in start .. start + 2 -> struct (idx, Vector3.UnitY * 0.01f) |]

                let fixture =
                    { model with
                        Vertices = Array.concat [ model.Vertices; frontVerts; belowVerts; behindVerts; overlayVerts ]
                        Indices = Array.append model.Indices [| first .. first + 11 |]
                        Materials = Array.append model.Materials [| frontMat; belowMat; behindMat; overlayMat |]
                        Morphs =
                            Array.append
                                model.Morphs
                                [|
                                    upperMorph "frontBrow" first
                                    upperMorph "belowEyeStrip" (first + 3)
                                    upperMorph "behindEyeStrip" (first + 6)
                                    upperMorph "faceOverlay" (first + 9)
                                |]
                    }

                let inferred = (MaterialProfile.load fixture None).Materials
                let baseIdx = model.Materials.Length
                Expect.equal inferred[baseIdx].SeeThrough 0.28f "front above-midline brow enables bleed"
                Expect.equal inferred[baseIdx + 1].SeeThrough 0.f "below-midline eye strip must not bleed"
                Expect.equal inferred[baseIdx + 2].SeeThrough 0.f "behind-eye strip must not bleed"
                let overlay = inferred[baseIdx + 3]
                Expect.notEqual overlay.Role MaterialProfile.Role.Hair "morph-driven front overlay must not use hair"
                Expect.equal overlay.Anime[12] 0.f "no hair specular on facial overlay"
                Expect.equal overlay.Layers[2] 0.f "no clearcoat on facial overlay"
            }
            test "profile tone mapping defaults to character and accepts AgX and LUT explicitly" {
                use tmp = new TempDir()

                let model =
                    { portraitModel () with
                        Materials = [||]
                    }

                let load option =
                    let json =
                        $"""{{"model":"portrait","modelSha256":"{String('A', 64)}","materials":[],"lighting":{{"direction":[0,1,0],"key":1,"fill":0,"rim":0,"shadow":0,"exposure":1{option}}}}}"""

                    MaterialProfile.tryLoad model (Some(tmp.Write "profile.json" json))

                Expect.equal (load "" |> ok).Post[3] 0.f "default"
                Expect.equal (load ""","toneMapping":"character" """ |> ok).Post[3] 0.f "explicit character"
                Expect.equal (load ""","toneMapping":"agx" """ |> ok).Post[3] 1.f "AgX"
                Expect.equal (load ""","toneMapping":"lut" """ |> ok).Post[3] 2.f "character LUT"
                Expect.isError (load ""","toneMapping":2 """) "numeric tone curve"
                Expect.isError (load ""","toneMapping":"other" """) "unknown tone curve"
            }
            testCase "native bridge rejects malformed asset tables before adapter selection"
            <| fun () ->
                let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

                if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
                    skiptest "Build avatar-native to exercise the native validation boundary."

                let bytes = [| 1uy; 2uy; 3uy |]

                let reject entries message =
                    try
                        use _renderer = GpuRaster.createWithAssets entries 0 1 "cpu"
                        failtest "Invalid assets created a renderer."
                    with :? InvalidOperationException as error ->
                        Expect.equal error.Message ("GPU renderer: " + message) "native refusal"

                    Expect.sequenceEqual bytes [| 1uy; 2uy; 3uy |] "caller data remained intact"

                let names = AvatarAssets.gpuNames ()
                Expect.equal names.Length 9 "GPU asset count"
                Expect.contains names "spatial.wgsl" "spatial HDR pass"

                for missing in names do
                    let entries =
                        [|
                            for name in names do
                                if name <> missing then
                                    name, bytes
                        |]

                    reject entries ("Missing GPU asset: " + missing)

                reject [| "scene.wgsl", bytes; "scene.wgsl", bytes |] "Duplicate GPU asset: scene.wgsl"

                reject [||] "Missing GPU asset: scene.wgsl"
                reject (Array.create (names.Length + 1) ("", bytes)) "Invalid GPU asset table."
                reject [| "other.wgsl", bytes |] "Unknown GPU asset name."
                reject [| "stage-visuals.wgsl" + String('x', 4078), bytes |] "Unknown GPU asset name."

                for entry in [ "", bytes; "scene.wgsl", [||]; "studio.bin", Array.zeroCreate 1048577 ] do
                    reject [| entry |] "Invalid GPU asset name, data, or size."

            testCase "character LUT and Kitty glow preserve exact background picking across all outputs"
            <| fun () ->
                let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

                if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
                    skiptest "Build avatar-native to render the HDR pixel fixture."

                use tmp = new TempDir()
                let model = portraitModel ()
                let width, height = 128, 96
                let columns, rows = width / 8, height / 16

                let state =
                    { Scene.initial with
                        Composition = Composition.Close
                        BackdropColor = 0u
                        ForegroundColor = 0xFFFFFFu
                    }

                // Place a 40x40 quad exactly on pixel boundaries. Its silhouette is known
                // independently of picking, even with hardware supersampling and MSAA.
                let anchor = model.Bones[1].Position

                let _, distance =
                    Camera.targetAndDistance anchor model.Height [||] state width height 1.f

                let step = 2.f * distance / (float32 height * Camera.projectionY state.Composition)
                let half = 20.f * step

                let quad =
                    [|
                        for x, y in [ -half, -half; -half, half; half, half; half, -half ] do
                            { model.Vertices[0] with
                                Position = anchor + Vector3(x, y, 0.f)
                                EdgeScale = 0.f
                            }
                    |]

                let fixture =
                    { model with
                        Vertices = quad
                        Indices = [| 0; 1; 2; 0; 2; 3 |]
                        Morphs = [||]
                        Materials =
                            [|
                                { model.Materials[0] with
                                    Diffuse = Vector4(1.f, 0.54f, 0.22f, 1.f)
                                    Count = 6
                                    EdgeEnabled = false
                                }
                            |]
                    }

                let identity =
                    {
                        Matrices = Array.create model.Bones.Length Matrix4x4.Identity
                        MorphWeights = [||]
                        HeadTransform = Matrix4x4.Identity
                    }

                let pose () = identity

                let profile =
                    tmp.Write
                        "hdr.json"
                        $"""{{
                          "model":"portrait","modelSha256":"{String('A', 64)}",
                          "lighting":{{"direction":[0,0.2,-1],"key":3,"fill":0.4,"rim":0.4,"shadow":0,
                                      "exposure":1,"bloom":0.8,"ao":0.5,"toneMapping":"lut"}},
                          "materials":[{{"index":0,"name":"0","role":"generic"}}]
                        }}"""

                use renderer = new GpuRaster.Renderer(fixture, materialProfile = profile)

                let graphics format scene =
                    let mutable samples = Array.empty

                    let copy w h (data: uint32 array) =
                        samples <- data[.. w * h * 2 - 1]
                        ValueNone

                    use frame =
                        renderer.RenderGraphicsFrame(
                            scene,
                            pose,
                            columns,
                            rows,
                            8,
                            16,
                            copy,
                            CancellationToken.None,
                            graphicsFormat = format
                        )

                    samples

                let verify (samples: uint32 array) =
                    Expect.equal samples.Length (width * height * 2) "complete frame"
                    let mutable lit = 0

                    for y = 0 to height - 1 do
                        for x = 0 to width - 1 do
                            let i = (y * width + x) * 2
                            let word, worldY = samples[i], samples[i + 1]

                            if x >= 44 && x < 84 && y >= 28 && y < 68 then
                                let expected = anchor.Y + (47.5f - float32 y) * step

                                // At 2x both rows are equidistant from the pixel center.
                                let offset = if renderer.IsSoftware then 0.f else 0.25f * step
                                let error = abs (BitConverter.UInt32BitsToSingle worldY - expected)

                                if word >>> 24 <> 1u || not (abs (error - offset) < 0.00002f) then
                                    failtestf "Unexpected PMX hit at (%d, %d): %08x, %08x" x y word worldY
                            else
                                if word >>> 24 <> 0u || worldY <> 0u then
                                    failtestf "Background hit at (%d, %d): %08x, %08x" x y word worldY

                                if word <> 0u then
                                    lit <- lit + 1

                    let center = samples[(48 * width + 64) * 2]
                    Expect.isGreaterThan (center &&& 255u) 150u "LUT foreground is bright"
                    lit

                let kitty =
                    graphics
                        GraphicsFormat.KittyPng
                        { state with
                            Mode = AvatarRenderMode.Sixel
                        }

                let sixel =
                    graphics
                        GraphicsFormat.SixelDcs
                        { state with
                            Mode = AvatarRenderMode.Graphics
                        }

                let lit = verify kitty
                Expect.isGreaterThan lit 0 "Kitty has outer glow"
                Expect.equal (verify sixel) 0 "Sixel has no outer glow"
                let edge = (48 * width + 42) * 2
                Expect.isGreaterThan (kitty[edge] &&& 255u) 10u "visible glow two pixels outside the silhouette"
                Expect.isGreaterThan (kitty[edge] &&& 255u) (kitty[0] &&& 255u) "glow falls off with distance"

                let light =
                    graphics GraphicsFormat.KittyPng { state with BackdropColor = 0xE0E0E0u }

                let lifted = light[edge] &&& 255u
                Expect.isTrue (lifted > 224u && lifted < 255u) "light backdrop brightens without clipping"

                use oversized = renderer.RenderFrame(state, pose, 512, 256)

                match oversized with
                | RenderedViewport.Frame _ -> failtest "Over-budget grid allocated"
                | RenderedViewport.Unavailable -> ()

                for mode in
                    [
                        AvatarRenderMode.Cell CellDisplay.Chars
                        AvatarRenderMode.Cell CellDisplay.Braille
                        AvatarRenderMode.Cell CellDisplay.Pixel
                        AvatarRenderMode.Graphics
                        AvatarRenderMode.Sixel
                    ] do
                    let cell = renderer.CaptureFrame({ state with Mode = mode }, pose, columns, rows)

                    Expect.equal (verify cell.Samples) 0 "cell backgrounds stay clean"

                use pixels = renderer.RenderPixels(state, pose, width, height)
                Expect.isTrue (pixels.Words.SequenceEqual(kitty.AsSpan())) "RenderPixels uses Kitty quality"
                let mono = graphics GraphicsFormat.KittyPng { state with Color = StageColor.Mono }
                Expect.isGreaterThan (verify mono) 0 "Mono glow"

                let monoSixel =
                    graphics GraphicsFormat.SixelDcs { state with Color = StageColor.Mono }

                Expect.equal (verify monoSixel) 0 "Mono Sixel has no outer glow"

                for samples in [ mono; monoSixel ] do
                    for i in 0..2 .. samples.Length - 2 do
                        let r, g, b =
                            int (samples[i] &&& 255u),
                            int ((samples[i] >>> 8) &&& 255u),
                            int ((samples[i] >>> 16) &&& 255u)

                        if max r (max g b) - min r (min g b) > 1 then
                            failtestf "Colored Mono sample at %d" (i / 2)

                // On Galatea's default cool-tinted theme (matching CompanionEncoder's monoRamp),
                // Mono removes scene hue from the orange quad's foreground and outer glow.
                let monoDefault =
                    graphics
                        GraphicsFormat.KittyPng
                        { Scene.initial with
                            Composition = Composition.Close
                            Color = StageColor.Mono
                        }

                let glowWord = monoDefault[edge]

                let glowR, glowG, glowB =
                    int (glowWord &&& 255u), int ((glowWord >>> 8) &&& 255u), int ((glowWord >>> 16) &&& 255u)

                Expect.isGreaterThan glowR 14 "Mono default theme still shows outer glow"
                Expect.isTrue (glowR <= glowB && glowG <= glowB) "orange scene hue does not leak into cool Mono glow"
                Expect.equal (monoDefault[edge] >>> 24) 0u "Mono default glow keeps background material 0"
                Expect.equal monoDefault[edge + 1] 0u "Mono default glow keeps background worldY 0"

                printfn "%s: %d glowing background pixels, no background hits" renderer.Description lit

            testCase "behind-face hidden brow cannot consume stencil or bleed over visible brow behind fringe"
            <| fun () ->
                let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

                if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
                    skiptest "Build avatar-native to exercise GPU stencil brow bleed."

                use tmp = new TempDir()
                let baseModel = portraitModel ()

                let makeQuad (verts: ResizeArray<Vertex>) z w h color =
                    let first = verts.Count
                    let y0, y1 = 8.9f - h, 8.9f + h

                    for x, y in [ -w, y0; -w, y1; w, y1; -w, y0; w, y1; w, y0 ] do
                        verts.Add
                            {
                                Position = Vector3(x, y, z)
                                Normal = -Vector3.UnitZ
                                UV = Vector2(0.5f, 0.5f)
                                Bones = [| 1 |]
                                Weights = [| 1.f |]
                                Sdef = None
                                EdgeScale = 0.f
                            }

                    {
                        Name = string first
                        Diffuse = color
                        Texture = -1
                        Specular = Vector3.Zero
                        Shininess = 0.f
                        Ambient = Vector3.Zero
                        SphereTexture = -1
                        SphereMode = 0
                        ToonTexture = -1
                        First = first
                        Count = 6
                        Surface = MaterialSurface.PmxInferred
                        DoubleSided = false
                        EdgeEnabled = false
                        EdgeSize = 0.f
                        EdgeColor = Vector4.Zero
                    }

                let renderOverlap (hiddenOffscreenX: float32) (browOffscreenX: float32) =
                    let verts = ResizeArray<Vertex>()
                    let faceMat = makeQuad verts -0.50f 0.60f 0.60f (Vector4(0.85f, 0.85f, 0.85f, 1.f))
                    // Earlier material index [1]: behind-face hidden expression strip (bright red), still at localZ > 0.30.
                    let hiddenMat = makeQuad verts -0.35f 0.45f 0.30f (Vector4(1.0f, 0.05f, 0.05f, 1.f))

                    if hiddenOffscreenX <> 0.f then
                        for i in hiddenMat.First .. hiddenMat.First + hiddenMat.Count - 1 do
                            let v = verts[i]

                            verts[i] <-
                                { v with
                                    Position = v.Position + Vector3(hiddenOffscreenX, 0.f, 0.f)
                                }

                    // Later material index [2]: real visible brow (bright green) in front of face.
                    let browMat = makeQuad verts -0.56f 0.45f 0.25f (Vector4(0.05f, 1.0f, 0.05f, 1.f))

                    if browOffscreenX <> 0.f then
                        for i in browMat.First .. browMat.First + browMat.Count - 1 do
                            let v = verts[i]

                            verts[i] <-
                                { v with
                                    Position = v.Position + Vector3(browOffscreenX, 0.f, 0.f)
                                }

                    // Front fringe [3] (dark blue) covering both brow and face in the forehead/brow band.
                    let fringeMat =
                        makeQuad verts -0.70f 0.55f 0.55f (Vector4(0.08f, 0.12f, 0.65f, 1.f))

                    let fixture =
                        { baseModel with
                            Vertices = verts.ToArray()
                            Indices = Array.init verts.Count id
                            Materials = [| faceMat; hiddenMat; browMat; fringeMat |]
                            Morphs = [||]
                        }

                    let json =
                        $"""{{
                          "model":"portrait","modelSha256":"{String('A', 64)}",
                          "lighting":{{"direction":[0,0.2,-1],"key":1.2,"fill":0.4,"rim":0,"shadow":0,"exposure":1}},
                          "materials":[
                            {{"index":0,"name":"0","role":"face"}},
                            {{"index":1,"name":"6","role":"generic","seeThrough":true}},
                            {{"index":2,"name":"12","role":"generic","seeThrough":true}},
                            {{"index":3,"name":"18","role":"hair"}}
                          ]
                        }}"""

                    let profPath = tmp.Write "i3-overlap.json" json

                    use renderer =
                        new StageRenderer.Renderer(fixture, gpu = "cpu", materialProfile = profPath)

                    let state =
                        { Scene.initial with
                            Composition = Composition.Close
                        }

                    use frame = renderer.RenderPixels(state, 96, 96)
                    let center = (32 * 96 + 48) * 2
                    let word = frame.Words[center]
                    int (word &&& 255u), int ((word >>> 8) &&& 255u), int ((word >>> 16) &&& 255u)

                let withHiddenAndBrow = renderOverlap 0.f 0.f
                let browOnly = renderOverlap 20.f 0.f
                let hiddenOnly = renderOverlap 0.f 20.f
                let neither = renderOverlap 20.f 20.f
                let r1, g1, b1 = withHiddenAndBrow
                Expect.equal withHiddenAndBrow browOnly "behind-face hidden brow must not alter visible brow bleed"
                Expect.equal hiddenOnly neither "behind-face hidden brow alone must never bleed"
                Expect.isGreaterThan g1 (r1 + 35) "visible green brow still bleeds through blue fringe"
                Expect.isGreaterThan b1 r1 "fringe remains dominant over green bleed"

            test "avatar and companion options parse, validate and round trip" {
                let avatar =
                    AvatarOptions.tryParse (JsonElement.Parse """{"model":"/tmp/test.pmx","display":"braille"}""")
                    |> ok

                Expect.equal (avatar |> AvatarOptions.toJson |> AvatarOptions.tryParse) (Ok avatar) "pmx"

                for json in
                    [
                        """{"model":"relative.pmx"}"""
                        """{"model":"/a.pmx","model":"/b.pmx"}"""
                        """{"model":"/a.pmx","bad":true}"""
                    ] do
                    Expect.isError (AvatarOptions.tryParse (JsonElement.Parse json)) json

                let settings =
                    { CompanionOptions.defaults with
                        Mode = CompanionMode.Character "golden"
                        Emotes = false
                    }

                Expect.equal
                    (settings |> CompanionOptions.toJson |> CompanionOptions.tryParse)
                    (Ok settings)
                    "companion"

                Expect.isError (CompanionOptions.tryParse (JsonElement.Parse """{"mode":"../path"}""")) "unsafe id"
            }
            test "load a real companion pack and reject duplicate manifest keys" {
                let source = Path.Combine(AppContext.BaseDirectory, "Golden", "companion")
                let pack = CompanionPack.load CancellationToken.None source |> ok
                Expect.equal pack.Id "golden" "decoded pack"
                use tmp = new TempDir()
                let json = File.ReadAllText(Path.Combine(source, "pack.json"))

                for file in Directory.GetFiles source do
                    File.Copy(file, tmp.Path(Path.GetFileName file))

                CompanionPack.load CancellationToken.None tmp.Root |> ok |> ignore
                tmp.Write "pack.json" (json.Insert(1, "\"id\":\"golden\",")) |> ignore

                Expect.isError (CompanionPack.load CancellationToken.None tmp.Root) "invalid manifest"
            }
            test "theme inheritance and built-in palettes" {
                Expect.isFalse BuiltInThemes.dark.isLight "dark"
                Expect.isTrue BuiltInThemes.light.isLight "light"
                use tmp = new TempDir()
                tmp.Write "base.json" """{"colors":{"editor.background":"#ffffff"}}""" |> ignore

                let file =
                    tmp.Write
                        "custom.json"
                        """{"name":"test","include":"base.json","colors":{"editor.foreground":"#000000"}}"""

                let theme = VsCodeTheme.loadFile tmp.Root file |> ok
                Expect.isTrue theme.isLight "inherited white"
                Expect.isError (VsCodeTheme.parse """{"colors":{},"colors":{}}""") "duplicate"
            }
            test "transcript retains source across Markdown reflow" {
                let entry =
                    {
                        id = "turn"
                        kind = AssistantMessage
                        summary = TranscriptSummary.plain "reply"
                        text = "**Hello** 界\n\n```fs\nlet one = 1\n```"
                        readFailed = false
                        state = ItemState.Complete
                        complete = true
                        expanded = true
                    }

                let state = TranscriptState().SetEntries([ entry ]).Layout(40, 10)
                Expect.isNonEmpty state.Rows "rendered rows"
                let narrow = state.Layout(8, 12)
                Expect.equal narrow.Entries [ entry ] "source"
                Expect.isGreaterThanOrEqual narrow.Rows.Length state.Rows.Length "wrap"

                Expect.isTrue
                    (TranscriptPresentation.isSpinning
                        { entry with
                            state = ItemState.Running
                            kind = Tool
                        })
                    "active tool"
            }
        ]
