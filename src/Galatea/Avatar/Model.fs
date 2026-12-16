namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text
open System.Security.Cryptography
open Galatea.ResultWorkflow

[<Struct>]
[<NoComparison>]
type Sdef =
    {
        Center: Vector3
        Radius0: Vector3
        Radius1: Vector3
    }

[<Struct>]
[<NoComparison>]
type Vertex =
    {
        Position: Vector3
        Normal: Vector3
        UV: Vector2
        Bones: int array
        Weights: float32 array
        Sdef: Sdef option
        EdgeScale: float32
    }

[<RequireQualifiedAccess>]
type AlphaPolicy =
    | Inferred
    | Opaque
    | Mask of cutoff: float32
    | Blend
    | BlendWithDepth

[<RequireQualifiedAccess>]
type CullMode =
    | None
    | Front
    | Back

[<RequireQualifiedAccess>]
type OutlineMode =
    | Pmx
    | None
    | World of width: float32
    | Screen of width: float32

[<NoComparison>]
type MToon =
    {
        AlphaPolicy: AlphaPolicy
        CullMode: CullMode
        RenderQueue: int
        UvTransform: Vector4
        ShadeTexture: int
        ShadeColor: Vector3
        ShadeShift: float32
        ShadeToony: float32
        MatcapFactor: Vector3
        AuthoredCompositing: bool
        Outline: OutlineMode
        OutlineLightingMixFactor: float32
    }

module MToon =
    let identityUv = Vector4(1.f, 1.f, 0.f, 0.f)

    let linear x =
        if x <= 0.04045f then
            x / 12.92f
        else
            ((x + 0.055f) / 1.055f) ** 2.4f

[<RequireQualifiedAccess; NoComparison>]
type MaterialSurface =
    | PmxInferred
    | AuthoredMToon of MToon

[<NoComparison>]
type Material =
    {
        Name: string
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
        Surface: MaterialSurface
        DoubleSided: bool
        EdgeEnabled: bool
        EdgeSize: float32
        EdgeColor: Vector4
    }

[<Struct>]
[<NoComparison>]
type IkLink =
    {
        Bone: int
        HasLimits: bool
        MinimumAngle: Vector3
        MaximumAngle: Vector3
    }

[<NoComparison>]
type IkChain =
    {
        Target: int
        LoopCount: int
        LimitAngle: float32
        Links: IkLink array
    }

[<NoComparison>]
type Bone =
    {
        Name: string
        EnglishName: string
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
        Ik: IkChain option
    }

[<Struct>]
[<NoComparison>]
type BoneMorphOffset =
    {
        Bone: int
        Translation: Vector3
        Rotation: Quaternion
    }

[<Struct>]
[<NoComparison>]
type MaterialMorphOffset =
    {
        Material: int
        IsAdditive: bool
        Diffuse: Vector4
        Specular: Vector3
        Shininess: float32
        Ambient: Vector3
        EdgeColor: Vector4
        EdgeSize: float32
        TextureTint: Vector4
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type MorphData =
    | Vertex of struct (int * Vector3) array
    | VertexNormal of positions: struct (int * Vector3) array * normals: struct (int * Vector3) array
    | Uv of struct (int * Vector2) array
    | Bone of BoneMorphOffset array
    | Group of struct (int * float32) array
    | Material of MaterialMorphOffset array
    | AdditionalUv

[<NoComparison>]
type Morph =
    {
        Name: string
        Data: MorphData
        DefaultWeight: float32
    }


[<Struct>]
[<NoComparison>]
type RigidBody =
    {
        Name: string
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
        Mode: byte
    }

[<Struct>]
[<NoComparison>]
type RigidJoint =
    {
        Name: string
        BodyA: int
        BodyB: int
        Position: Vector3
        Rotation: Vector3
        RotationMin: Vector3
        RotationMax: Vector3
        SpringRotation: Vector3
    }

[<NoComparison>]
type Humanoid =
    {
        Hips: int
        Spine: int
        Chest: int
        UpperChest: int
        Neck: int
        Head: int
        LeftEye: int
        RightEye: int
        BothEyes: int
        LeftShoulder: int
        RightShoulder: int
        LeftUpperArm: int
        RightUpperArm: int
        LeftLowerArm: int
        RightLowerArm: int
        LeftHand: int
        RightHand: int
    }

[<NoComparison>]
type ExpressionBindings =
    {
        Neutral: int
        Blink: int
        BlinkLeft: int
        BlinkRight: int
        Happy: int
        Angry: int
        Sad: int
        Relaxed: int
        Surprise: int
        Shy: int
        HappyMouth: int
        ShyMouth: int
        MouthA: int
        MouthI: int
        MouthU: int
        MouthE: int
        MouthO: int
        LookUp: int
        LookDown: int
        LookLeft: int
        LookRight: int
    }

[<RequireQualifiedAccess>]
type GazeMode =
    | Bone
    | Expression

[<Struct; NoComparison>]
type GazeRange =
    {
        InputMaxValue: float32
        OutputScale: float32
    }

[<NoComparison>]
type GazeRanges =
    {
        HorizontalInner: GazeRange option
        HorizontalOuter: GazeRange option
        VerticalUp: GazeRange option
        VerticalDown: GazeRange option
    }

[<RequireQualifiedAccess; NoComparison>]
type SpringLimit =
    | Free
    | Cone of angle: float32 * rotation: Quaternion
    | Hinge of angle: float32 * rotation: Quaternion
    | Spherical of pitch: float32 * yaw: float32 * rotation: Quaternion

[<Struct; NoComparison>]
type SpringJoint =
    {
        Node: int
        HitRadius: float32
        Stiffness: float32
        GravityPower: float32
        GravityDir: Vector3
        DragForce: float32
        Limit: SpringLimit
    }

[<Struct; NoComparison>]
type SpringCollider =
    {
        Node: int
        Offset: Vector3
        Tail: Vector3
        Radius: float32
        IsCapsule: bool
    }

[<NoComparison>]
type SpringChain =
    {
        Joints: SpringJoint array
        ColliderGroups: int array
        Center: int option
    }

[<NoComparison>]
type SpringRig =
    {
        Chains: SpringChain array
        ColliderGroups: SpringCollider array array
    }

[<NoComparison>]
type PortraitLandmarks =
    {
        Head: int
        LeftEye: int
        RightEye: int
        BothEyes: int
        EyeCenter: Vector3
        HasTorso: bool
    }

[<RequireQualifiedAccess>]
type ExpressionOverride =
    | None
    | Block
    | Blend

[<RequireQualifiedAccess>]
type MaterialColorType =
    | Color
    | ShadeColor
    | MatcapColor
    | OutlineColor

[<Struct; NoComparison>]
type MaterialColorBind =
    {
        Material: int
        BindType: MaterialColorType
        TargetValue: Vector4
    }

[<Struct; NoComparison>]
type TextureTransformBind =
    {
        Material: int
        Scale: Vector2
        Offset: Vector2
    }

[<NoComparison>]
type ExpressionRule =
    {
        MorphIndex: int
        IsBinary: bool
        OverrideBlink: ExpressionOverride
        OverrideLookAt: ExpressionOverride
        OverrideMouth: ExpressionOverride
        MaterialColorBinds: MaterialColorBind array
        TextureTransformBinds: TextureTransformBind array
    }

[<RequireQualifiedAccess; NoComparison>]
type ConstraintKind =
    | Rotation
    | Roll of axis: Vector3
    | Aim of axis: Vector3

[<NoComparison>]
type NodeConstraint =
    {
        Source: int
        Destination: int
        Weight: float32
        Kind: ConstraintKind
    }

[<RequireQualifiedAccess; NoComparison>]
type ConstraintStep =
    | Apply of NodeConstraint
    | UpdateWorld of node: int

[<NoComparison>]
type RigBindings =
    {
        Humanoid: Humanoid
        Expressions: ExpressionBindings
        ExpressionRules: ExpressionRule array
        Constraints: ConstraintStep array
        Gaze: GazeMode
        Ranges: GazeRanges
        Springs: SpringRig
    }

module RigBindings =
    // Each slot has one VRM key and one exact PMX procedural name. Empty names are unbound.
    let resolve bone expression gaze springs =
        let humanoid =
            {
                Hips = bone "hips" "下半身"
                Spine = bone "spine" "上半身"
                Chest = bone "chest" "上半身2"
                UpperChest = bone "upperChest" ""
                Neck = bone "neck" "首"
                Head = bone "head" "頭"
                LeftEye = bone "leftEye" "左目"
                RightEye = bone "rightEye" "右目"
                BothEyes = bone "bothEyes" "両目"
                LeftShoulder = bone "leftShoulder" "左肩"
                RightShoulder = bone "rightShoulder" "右肩"
                LeftUpperArm = bone "leftUpperArm" "左腕"
                RightUpperArm = bone "rightUpperArm" "右腕"
                LeftLowerArm = bone "leftLowerArm" "左ひじ"
                RightLowerArm = bone "rightLowerArm" "右ひじ"
                LeftHand = bone "leftHand" "左手首"
                RightHand = bone "rightHand" "右手首"
            }

        let expressions =
            {
                Neutral = expression "neutral" ""
                Blink = expression "blink" "まばたき"
                BlinkLeft = expression "blink_l" ""
                BlinkRight = expression "blink_r" ""
                Happy = expression "joy" "にこり"
                Angry = expression "angry" "怒り"
                Sad = expression "sorrow" "困る"
                Relaxed = expression "fun" "なごみ"
                Surprise = expression "surprise" "びっくり"
                Shy = expression "shy" "照れ"
                HappyMouth = expression "happyMouth" "わらい口"
                ShyMouth = expression "shyMouth" "ω"
                MouthA = expression "a" "あ"
                MouthI = expression "i" "い"
                MouthU = expression "u" "う"
                MouthE = expression "e" "え"
                MouthO = expression "o" "お"
                LookUp = expression "lookUp" ""
                LookDown = expression "lookDown" ""
                LookLeft = expression "lookLeft" ""
                LookRight = expression "lookRight" ""
            }

        {
            Humanoid = humanoid
            Expressions = expressions
            ExpressionRules = [||]
            Constraints = [||]
            Gaze = gaze
            Ranges =
                {
                    HorizontalInner = None
                    HorizontalOuter = None
                    VerticalUp = None
                    VerticalDown = None
                }
            Springs = springs
        }

    let pmx (bones: Bone array) (morphs: Morph array) =
        let find items nameOf _ name =
            if name = "" then
                -1
            else
                items
                |> Array.tryFindIndex (fun item -> nameOf item = name)
                |> Option.defaultValue -1

        resolve (find bones _.Name) (find morphs _.Name) GazeMode.Bone { Chains = [||]; ColliderGroups = [||] }

[<Struct; NoComparison>]
type SkinSlot = { Node: int; InverseBind: Matrix4x4 }

[<NoComparison>]
type AffineBind =
    {
        LocalTranslation: Vector3 array
        LocalRotation: Quaternion array
        LocalScale: Vector3 array
        RestLocal: Matrix4x4 array
        RestWorld: Matrix4x4 array
        InverseRestWorld: Matrix4x4 array
        RestWorldRotation: Quaternion array
        Palette: SkinSlot array
    }

[<RequireQualifiedAccess; NoComparison>]
type BindLayout =
    | TranslationOnly
    | Affine of AffineBind

module BindLayout =
    let count boneCount =
        function
        | BindLayout.TranslationOnly -> boneCount
        | BindLayout.Affine bind -> bind.Palette.Length

    let node layout slot =
        match layout with
        | BindLayout.TranslationOnly -> slot
        | BindLayout.Affine bind -> bind.Palette[slot].Node

    let fill (slots: SkinSlot array) (world: Matrix4x4 array) (output: Matrix4x4 array) =
        for i = 0 to slots.Length - 1 do
            let slot = slots[i]
            output[i] <- slot.InverseBind * world[slot.Node]

    let restPalette =
        function
        | BindLayout.TranslationOnly -> Array.empty
        | BindLayout.Affine bind ->
            let matrices = Array.zeroCreate bind.Palette.Length
            fill bind.Palette bind.RestWorld matrices
            matrices

    let blend (palette: Matrix4x4 array) (v: Vertex) =
        let mutable m = Matrix4x4.Multiply(palette[v.Bones[0]], v.Weights[0])

        for i = 1 to v.Bones.Length - 1 do
            m <- m + Matrix4x4.Multiply(palette[v.Bones[i]], v.Weights[i])

        m

    let restBounds layout (vertices: Vertex array) =
        let palette = restPalette layout
        let mutable low = Vector3(Single.PositiveInfinity)
        let mutable high = Vector3(Single.NegativeInfinity)

        for v in vertices do
            let p =
                if palette.Length = 0 then
                    v.Position
                else
                    Vector3.Transform(v.Position, blend palette v)

            if not (Single.IsFinite(p.LengthSquared())) then
                raise (InvalidDataException "Invalid rest position.")

            low <- Vector3.Min(low, p)
            high <- Vector3.Max(high, p)

        struct (low, high)

[<NoComparison>]
type Model =
    {
        Name: string
        SourceSha256: string option
        Portrait: PortraitLandmarks option
        Vertices: Vertex array
        Indices: int array
        Textures: TextureImage array
        Materials: Material array
        Rig: RigBindings
        Bones: Bone array
        BindLayout: BindLayout
        Morphs: Morph array
        RigidBodies: RigidBody array
        Joints: RigidJoint array
        Height: float32
    }

[<NoComparison>]
type internal RuntimeRig =
    {
        Head: int
        Bindings: RigBindings
        Bones: Bone array
        BindLayout: BindLayout
        Height: float32
        Morphs: Morph array
        RigidBodies: RigidBody array
        Joints: RigidJoint array
    }

module internal RuntimeRig =
    let ofModel (model: Model) =
        {
            Head =
                match model.Portrait with
                | Some p -> p.Head
                | None -> model.Rig.Humanoid.Head
            BindLayout = model.BindLayout
            Bindings = model.Rig
            Bones = model.Bones
            Height = model.Height
            // Name lookups, group targets, and GPU weights all use the original slots.
            Morphs =
                model.Morphs
                |> Array.map (fun morph ->
                    match morph.Data with
                    | MorphData.VertexNormal _
                    | MorphData.Vertex _ ->
                        { morph with
                            Data = MorphData.Vertex Array.empty
                        }
                    | MorphData.Uv _ ->
                        { morph with
                            Data = MorphData.Uv Array.empty
                        }
                    | _ -> morph)
            RigidBodies = model.RigidBodies
            Joints = model.Joints
        }

module Bone =
    let simple name position parent =
        {
            Name = name
            EnglishName = ""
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
            Ik = None
        }

/// Shared rest-pose landmarks for framing, head-space shading and material inference.
module internal PortraitRig =
    let private landmarks (bones: Bone array) height head left right both hasTorso =
        let paired = left >= 0 && right >= 0

        if head < 0 || head >= bones.Length then
            None
        else
            let center =
                if paired then
                    (bones[left].Position + bones[right].Position) * 0.5f
                elif
                    both >= 0
                    && bones[both].Position.Y >= bones[head].Position.Y - height * 0.02f
                    && bones[both].Position.Y <= bones[head].Position.Y + height * 0.085f
                then
                    bones[both].Position
                else
                    bones[head].Position + Vector3(0.f, height * 0.052f, 0.f)

            Some
                {
                    Head = head
                    LeftEye = left
                    RightEye = right
                    BothEyes = both
                    EyeCenter = center
                    HasTorso = bones[head].Parent >= 0 || paired || hasTorso
                }

    let ofHumanoid bones height (h: Humanoid) =
        landmarks bones height h.Head h.LeftEye h.RightEye h.BothEyes (h.Neck >= 0 || h.Spine >= 0 || h.Hips >= 0)

    let pmx (bones: Bone array) height =

        let key (name: string) =
            let local = name.Substring(name.LastIndexOf(':') + 1)
            local.ToLowerInvariant().Replace("_", "").Replace(" ", "").Replace(".", "").Replace("-", "")

        let names = bones |> Array.map (fun bone -> key bone.Name)
        let english = bones |> Array.map (fun bone -> key bone.EnglishName)

        let index primary aliases =
            let matches name = List.contains name aliases

            Array.tryFindIndex ((=) primary) names
            |> Option.orElseWith (fun () -> Array.tryFindIndex matches names)
            |> Option.orElseWith (fun () -> Array.tryFindIndex matches english)
            |> Option.defaultValue -1

        let left = index "左目" [ "左目連動"; "lefteye"; "eyeleft"; "eyel"; "leye"; "jadjleye" ]

        let right =
            index "右目" [ "右目連動"; "righteye"; "eyeright"; "eyer"; "reye"; "jadjreye" ]

        let both = index "両目" [ "eyes"; "botheyes" ]
        let paired = left >= 0 && right >= 0

        let namedHead =
            index "頭" [ "head"; "头"; "bip01head"; "bip001head"; "jbipchead"; "mixamorighead" ]

        let head =
            if namedHead >= 0 then
                namedHead
            elif paired && bones[left].Parent = bones[right].Parent then
                let parent = bones[left].Parent

                if parent >= 0 && parent = both then
                    bones[parent].Parent
                else
                    parent
            else
                -1

        landmarks
            bones
            height
            head
            left
            right
            both
            (index "首" [ "上半身"; "下半身"; "neck"; "spine"; "chest"; "torso"; "hips" ] >= 0)

module Morph =
    let vertex name offsets =
        {
            Name = name
            DefaultWeight = 0.f
            Data = MorphData.Vertex offsets
        }

    let vertices morph =
        match morph.Data with
        | MorphData.VertexNormal(offsets, _)
        | MorphData.Vertex offsets -> offsets
        | _ -> Array.empty

    let normals morph =
        match morph.Data with
        | MorphData.VertexNormal(_, offsets) -> offsets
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
    let internal maximumFileBytes = 128L * 1024L * 1024L
    let internal maximumVertices = 1000000
    let internal maximumIndices = 4000000
    let internal maximumBones = 10000
    let internal maximumMorphs = 10000
    let internal maximumMorphEntries = 1000000

    type private TextureSource =
        | TextureFile of path: string * width: int * height: int
        | DefaultToon of slot: int

    let private toonHeight = 256

    let private toonShadows =
        [|
            210, 202, 204
            202, 204, 216
            211, 194, 184
            195, 197, 207
            191, 183, 201
            192, 178, 173
            173, 182, 195
            175, 169, 186
            167, 158, 155
            150, 153, 168
        |]

    let private defaultToon slot =
        let red, green, blue = toonShadows[slot]
        let width = 0.8 - 0.075 * float slot
        let start = 0.54 - width * 0.5

        let rgba = Array.zeroCreate<byte>(toonHeight * 4)

        for row = 0 to toonHeight - 1 do
            let position = float row / float (toonHeight - 1)
            let t = Math.Clamp((position - start) / width, 0.0, 1.0)
            let shade = t * t * (3.0 - 2.0 * t)

            let channel tint =
                byte (Math.Round(255.0 + shade * float (tint - 255)))

            let offset = row * 4
            rgba[offset] <- channel red
            rgba[offset + 1] <- channel green
            rgba[offset + 2] <- channel blue
            rgba[offset + 3] <- 255uy

        {
            Width = 1
            Height = toonHeight
            Rgba = rgba
        }

    let private findTexture (path: string) =
        let exact =
            try
                File.GetAttributes(path) &&& FileAttributes.Directory = enum<FileAttributes> 0
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> false

        if exact then
            Some path
        else
            let directory = Path.GetDirectoryName(path.AsSpan()).ToString()
            let name = Path.GetFileName path

            try
                match
                    Directory.EnumerateFiles directory
                    |> Seq.filter (fun candidate ->
                        String.Equals(Path.GetFileName candidate, name, StringComparison.OrdinalIgnoreCase))
                    |> Seq.truncate 2
                    |> Seq.toList
                with
                | [ candidate ] -> Some candidate
                | _ -> None
            with :? DirectoryNotFoundException ->
                None

    let private finiteVec3 (v: Vector3) =
        Single.IsFinite v.X && Single.IsFinite v.Y && Single.IsFinite v.Z

    let private finiteVec4 (v: Vector4) =
        Single.IsFinite v.X
        && Single.IsFinite v.Y
        && Single.IsFinite v.Z
        && Single.IsFinite v.W

    let internal tryTextureBudget (model: Model) =
        result {
            let budget = TextureBudget()

            for texture in model.Textures do
                do!
                    check
                        (budget.TryReserve(int64 texture.Width * int64 texture.Height))
                        "Avatar textures exceed the combined 256 Mi-pixel budget."

            return budget
        }

    let textureBudget model =
        tryTextureBudget model |> Result.defaultWith invalidOp

    let private opaqueTexture reserve (textures: ResizeArray<TextureImage>) retainAlpha source =
        let original = textures[source]
        let mutable alpha = 3

        while alpha < original.Rgba.Length && original.Rgba[alpha] = 255uy do
            alpha <- alpha + 4

        if alpha >= original.Rgba.Length then
            source
        else
            let rgba =
                if retainAlpha then
                    reserve (int64 original.PixelCount)
                    Array.copy original.Rgba
                else
                    original.Rgba

            while alpha < rgba.Length do
                rgba[alpha] <- 255uy
                alpha <- alpha + 4

            if retainAlpha then
                textures.Add { original with Rgba = rgba }
                textures.Count - 1
            else
                source

    // Upload premultiplies albedo. Preserve RGB under zero alpha for opaque surfaces,
    // retaining a distinct alpha-bearing source if another material uses it.
    let internal prepareTextures
        (budget: TextureBudget)
        retainAlpha
        (textures: TextureImage array)
        (materials: Material array)
        =
        let images = ResizeArray<TextureImage>(textures)
        let opaque = System.Collections.Generic.Dictionary<int, int>()

        let reserve n =
            if not (budget.TryReserve n) then
                raise (InvalidDataException "Avatar textures exceed the combined 256 Mi-pixel budget.")

        let solid source =
            if source < 0 then
                -1
            else
                match opaque.TryGetValue source with
                | true, i -> i
                | false, _ ->
                    let i = opaqueTexture reserve images (retainAlpha source) source
                    opaque.Add(source, i)
                    i

        let parts =
            materials
            |> Array.map (fun m ->
                match m.Surface with
                | MaterialSurface.PmxInferred -> m
                | MaterialSurface.AuthoredMToon settings ->
                    { m with
                        Texture =
                            if settings.AlphaPolicy = AlphaPolicy.Opaque then
                                solid m.Texture
                            else
                                m.Texture
                        SphereTexture = solid m.SphereTexture
                        Surface =
                            MaterialSurface.AuthoredMToon
                                { settings with
                                    ShadeTexture = solid settings.ShadeTexture
                                }
                    })

        images.ToArray(), parts

    let private formatError section reason =
        InvalidDataException($"PMX %s{section}: %s{reason}")

    let private parse (path: string) setSection sectionError (fileBytes: byte array) =
        let invalid reason = raise (sectionError reason)

        let sourceSha256 = Convert.ToHexString(SHA256.HashData fileBytes)
        use stream = new MemoryStream(fileBytes, false)
        use r = new BinaryReader(stream)

        let count limit =
            let n = r.ReadInt32()

            if n < 0 || n > limit then
                invalid $"Invalid PMX count %d{n}; expected 0 to %d{limit}."

            n

        let skip n =
            if n < 0 || stream.Position + int64 n > stream.Length then
                invalid "Truncated PMX data."

            stream.Position <- stream.Position + int64 n

        let v2 () = Vector2(r.ReadSingle(), r.ReadSingle())

        let v3 () =
            Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())

        let v4 () =
            Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle())

        let signature = r.ReadBytes 4

        if signature.Length <> 4 then
            invalid "Truncated PMX signature."

        if Encoding.ASCII.GetString signature <> "PMX " then
            invalid "Expected a PMX model."

        let version = r.ReadSingle()

        if version <> 2.0f then
            invalid "The avatar importer accepts PMX 2.0."

        let headerLength = int (r.ReadByte())
        let globals = r.ReadBytes headerLength

        if globals.Length <> headerLength then
            invalid "Truncated PMX header."

        if globals.Length <> 8 then
            invalid "Unsupported PMX header."

        let encoding = if globals[0] = 0uy then Encoding.Unicode else Encoding.UTF8

        let str () =
            let length = count 1048576
            let bytes = r.ReadBytes length

            if bytes.Length <> length then
                invalid "Truncated PMX string."

            encoding.GetString bytes

        let index slot unsigned =
            match globals[slot], unsigned with
            | 1uy, true -> int (r.ReadByte())
            | 1uy, false -> int (r.ReadSByte())
            | 2uy, true -> int (r.ReadUInt16())
            | 2uy, false -> int (r.ReadInt16())
            | 4uy, _ -> r.ReadInt32()
            | _ -> invalid "Unsupported PMX index size."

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
                invalid "Non-finite PMX vertex attribute or skin weight."

            value

        setSection "vertices"

        let vertices =
            Array.init (count maximumVertices) (fun _ ->
                let position, normal, uv = v3 (), v3 (), v2 ()

                if
                    not (
                        finiteVec3 position
                        && finiteVec3 normal
                        && Single.IsFinite uv.X
                        && Single.IsFinite uv.Y
                    )
                then
                    invalid "Non-finite PMX vertex attribute."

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
                                invalid "Non-finite SDEF input."

                            if weight < 0.f || weight > 1.f then
                                invalid "Invalid SDEF weight."

                            sdef <-
                                Some
                                    {
                                        Center = center
                                        Radius0 = r0
                                        Radius1 = r1
                                    }

                        [| a; b |], [| weight; 1.f - weight |]
                    | 2uy ->
                        [| index 5 false; index 5 false; index 5 false; index 5 false |],
                        [| vertexSingle (); vertexSingle (); vertexSingle (); vertexSingle () |]
                    | _ -> invalid $"Unsupported skinning type %d{kind}."

                let edgeScale = Math.Clamp(vertexSingle (), 0.f, 4.f)

                {
                    Position = position
                    Normal = normal
                    UV = uv
                    Bones = bones
                    Weights = weights
                    Sdef = sdef
                    EdgeScale = edgeScale
                })

        let mutable minY = Single.PositiveInfinity
        let mutable maxY = Single.NegativeInfinity

        for vertex in vertices do
            minY <- min minY vertex.Position.Y
            maxY <- max maxY vertex.Position.Y

        let height = maxY - minY

        if not (Single.IsFinite height) || height <= 0.f then
            invalid "PMX vertex bounds require a finite, positive height."

        setSection "indices"

        let indexCount = count maximumIndices

        if indexCount % 3 <> 0 then
            invalid "Invalid PMX triangle indices."

        let indices = Array.zeroCreate<int> indexCount
        let vLen = vertices.Length

        for k in 0 .. indexCount - 1 do
            let idx = index 2 true

            if idx < 0 || idx >= vLen then
                invalid "Invalid PMX triangle indices."

            indices[k] <- idx

        setSection "textures"

        let root =
            Path.GetFullPath(
                Path.GetDirectoryName path
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalid "Missing model directory.")
            )
            + Path.DirectorySeparatorChar.ToString()

        let texturePaths = Array.init (count 1024) (fun _ -> str ())
        setSection "materials"

        let sharedToons = ResizeArray<int>()

        let textureIndex value =
            if value < -1 || value >= texturePaths.Length then
                invalid "Invalid PMX material texture index."

            value

        let color (v: Vector3) =
            if
                [| v.X; v.Y; v.Z |]
                |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f)
            then
                invalid "PMX material RGB must be finite and between zero and one."

            v

        let mutable first = 0

        let materialCount = r.ReadInt32()

        if materialCount < 1 || materialCount > maximumMaterials then
            invalid $"Avatar models require 1 to %d{maximumMaterials} materials; found %d{materialCount}."

        let materials =
            Array.init materialCount (fun _ ->
                let name = str ()
                str () |> ignore
                let diffuse = v4 ()
                let specular = color (v3 ())
                let shininess = r.ReadSingle()
                let ambient = color (v3 ())

                if not (Single.IsFinite shininess) || shininess < 0.f then
                    invalid "Invalid PMX specular exponent."

                let flags = r.ReadByte()
                let edgeColor = v4 ()
                let edgeSize = r.ReadSingle()
                let texture = textureIndex (index 3 false)
                let sphereTexture = textureIndex (index 3 false)
                let sphereMode = int (r.ReadByte())

                if sphereMode > 2 then
                    invalid
                        "Sphere subtexture mode requires additional UV support; this importer supports modes 0, 1, and 2."

                let toonTexture =
                    match r.ReadByte() with
                    | 0uy -> textureIndex (index 3 false)
                    | 1uy ->
                        let shared = int (r.ReadByte())

                        if shared > 9 then
                            invalid "Invalid PMX shared Toon index."

                        if not (sharedToons.Contains shared) then
                            sharedToons.Add shared

                        texturePaths.Length + sharedToons.IndexOf shared
                    | _ -> invalid "Invalid PMX shared Toon flag."

                str () |> ignore
                let n = count indices.Length

                if n % 3 <> 0 || n > indices.Length - first then
                    invalid "Invalid PMX material triangle range."

                let material =
                    {
                        Name = name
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
                        Surface = MaterialSurface.PmxInferred
                        DoubleSided = flags &&& 1uy <> 0uy
                        EdgeEnabled = flags &&& 16uy <> 0uy
                        EdgeSize = edgeSize
                        EdgeColor = edgeColor
                    }

                first <- first + n
                material)

        if first <> indices.Length then
            invalid "Material ranges do not cover the mesh."

        setSection "bones"

        let bones =
            Array.init (count maximumBones) (fun _ ->
                let name = str ()
                let english = str ()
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

                                {
                                    Bone = linkBone
                                    HasLimits = validLimits
                                    MinimumAngle = lo
                                    MaximumAngle = hi
                                })

                        if target >= 0 && loops > 0 && Single.IsFinite limitAngle && limitAngle > 0.f then
                            Some
                                {
                                    Target = target
                                    LoopCount = min 40 loops
                                    LimitAngle = Math.Clamp(limitAngle, 0.001f, MathF.PI)
                                    Links = links
                                }
                        else
                            None
                    else
                        None

                {
                    Name = name
                    EnglishName = english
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
                    Ik = ik
                })

        setSection "morphs"

        let mutable remainingMorphEntries = maximumMorphEntries

        let morphs =
            Array.init (count maximumMorphs) (fun _ ->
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
                    | _ -> invalid $"Unsupported morph type %d{kind}."

                let mutable entries = 0

                for _ in 1..n do
                    match data with
                    | MorphData.Group groupOffsets ->
                        let target = index 6 false
                        let factor = r.ReadSingle()

                        if target >= 0 && Single.IsFinite factor && factor <> 0.f then
                            groupOffsets[entries] <- struct (target, Math.Clamp(factor, -4.f, 4.f))
                            entries <- entries + 1
                    | MorphData.VertexNormal _ -> invalidOp "Unexpected PMX normal morph."
                    | MorphData.Vertex offsets ->
                        let i = index 2 true
                        let delta = v3 ()

                        if i < 0 || i >= vertices.Length then
                            invalid "Invalid morph vertex."

                        offsets[entries] <- struct (i, delta)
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
                                {
                                    Bone = b
                                    Translation = translation
                                    Rotation = normQ
                                }

                            entries <- entries + 1
                    | MorphData.Uv uvOffsets ->
                        let i = index 2 true
                        let delta = v4 ()

                        if i < 0 || i >= vertices.Length then
                            invalid "Invalid UV morph vertex."

                        if
                            Single.IsFinite delta.X
                            && Single.IsFinite delta.Y
                            && (delta.X <> 0.f || delta.Y <> 0.f)
                        then
                            uvOffsets[entries] <- struct (i, Vector2(delta.X, delta.Y))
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
                                {
                                    Material = targetMaterial
                                    IsAdditive = (op = 1uy)
                                    Diffuse = diffuse
                                    Specular = specular
                                    Shininess = shininess
                                    Ambient = ambient
                                    EdgeColor = edgeColor
                                    EdgeSize = edgeSize
                                    TextureTint = textureTint
                                }

                            entries <- entries + 1

                {
                    Name = name
                    DefaultWeight = 0.f
                    Data =
                        match data with
                        | MorphData.Group offsets -> MorphData.Group offsets[.. entries - 1]
                        | MorphData.VertexNormal _
                        | MorphData.Vertex _ -> data
                        | MorphData.Bone offsets -> MorphData.Bone offsets[.. entries - 1]
                        | MorphData.Uv offsets -> MorphData.Uv offsets[.. entries - 1]
                        | MorphData.Material offsets -> MorphData.Material offsets[.. entries - 1]
                        | MorphData.AdditionalUv -> data
                })

        // Optional trailing PMX sections: DisplayFrames, RigidBodies, Joints.
        setSection "display frames"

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
                    | kind -> invalid $"Unsupported PMX display element %d{kind}."

        setSection "rigid bodies"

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

                    {
                        Name = bodyName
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
                        Mode = mode
                    })
            else
                [||]

        setSection "joints"

        let joints =
            if stream.Position < stream.Length then
                Array.init (count 10000) (fun _ ->
                    let jointName = str ()
                    str () |> ignore
                    let kind = r.ReadByte()

                    if kind <> 0uy then
                        // PMX 2.0 defines only 6DOF spring joints; skip unknown extensions safely if bounded.
                        invalid $"Unsupported PMX joint kind %d{kind}."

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

                    {
                        Name = jointName
                        BodyA = bodyA
                        BodyB = bodyB
                        Position = pos
                        Rotation = rot
                        RotationMin = rotMin
                        RotationMax = rotMax
                        SpringRotation = springRot
                    })
            else
                [||]

        setSection "bones"

        for i in 0 .. bones.Length - 1 do
            let mutable parent = bones[i].Parent
            let mutable steps = 0

            while parent <> -1 do
                if parent < 0 || parent >= bones.Length || steps >= bones.Length then
                    invalid "Invalid bone hierarchy."

                steps <- steps + 1
                parent <- bones[parent].Parent

        setSection "vertices"

        for v in vertices do
            for i in v.Bones do
                if i < 0 || i >= bones.Length then
                    invalid "Invalid skinning bone."

        setSection "texture files"
        let budget = TextureBudget()

        let reserve pixels =
            if not (budget.TryReserve pixels) then
                invalid "Avatar textures exceed the combined 256 Mi-pixel budget."

        let localPaths =
            texturePaths
            |> Array.map (fun relative ->
                if relative.Contains '\000' then
                    invalid "Texture path contains a NUL character."

                let path = Path.GetFullPath(Path.Combine(root, relative.Replace('\\', '/')))

                let within = Path.GetRelativePath(root, path)

                if
                    Path.IsPathRooted within
                    || within = ".."
                    || within.StartsWith(".." + Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                then
                    invalid "Texture escapes model directory."

                findTexture path
                |> Option.defaultWith (fun () -> invalid $"Missing or ambiguous texture: %s{relative}."))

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
                let struct (w, h) = TextureImage.inspectAndReserve reserve 8192 p
                let uIdx = uniqueList.Count
                uniquePathIndex[p] <- uIdx
                uniqueList.Add(TextureFile(p, w, h))
                slotToUnique[i] <- uIdx

        for i = 0 to sharedToons.Count - 1 do
            reserve (int64 toonHeight)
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
                    opaqueIndices[source] <- opaqueTexture reserve textures (albedo.Contains source) source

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
                            opaqueIndex m.SphereTexture
                })

        {
            Name = name
            SourceSha256 = Some sourceSha256
            Portrait = PortraitRig.pmx bones height
            Vertices = vertices
            Indices = indices
            Textures = textures.ToArray()
            Materials = materials
            BindLayout = BindLayout.TranslationOnly
            Rig = RigBindings.pmx bones morphs
            Bones = bones
            Morphs = morphs
            RigidBodies = rigidBodies
            Joints = joints
            Height = height
        }

    let internal parsePmx path fileBytes =
        let mutable section = "header"

        try
            parse path (fun value -> section <- value) (fun reason -> formatError section reason) fileBytes
        with :? EndOfStreamException as error when section <> "texture files" ->
            raise (InvalidDataException($"PMX %s{section}: Truncated PMX data.", error))
