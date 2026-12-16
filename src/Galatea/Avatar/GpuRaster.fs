namespace Galatea.Avatar

open System
open System.Buffers
open System.Numerics
open System.Runtime.InteropServices
open System.Text
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Galatea.Terminal

/// Each native step yields for at most a two-millisecond requested slice, without a blocking driver wait.
module GpuCompletion =
    let wait (step: unit -> bool) (token: CancellationToken) (timeout: TimeSpan) =
        if timeout <= TimeSpan.Zero then
            invalidArg "timeout" "Readback timeout must be positive."

        let timeoutTicks = timeout.Ticks
        let start = Stopwatch.GetTimestamp()
        let mutable ready = false

        while not ready do
            token.ThrowIfCancellationRequested()

            if Stopwatch.GetElapsedTime(start).Ticks >= timeoutTicks then
                raise (TimeoutException("GPU readback timed out."))

            ready <- step ()

/// Offscreen graphics and adaptive character matching through wgpu-native.
module GpuRaster =
    [<Literal>]
    let private viewportUnavailable = -1

    let internal headAxes (matrix: Matrix4x4) =
        let unitOr fallback (v: Vector3) =
            let len2 = v.LengthSquared()

            if len2 > 1e-8f && Single.IsFinite len2 then
                v / sqrt len2
            else
                fallback

        let forward =
            Vector3.TransformNormal(-Vector3.UnitZ, matrix) |> unitOr -Vector3.UnitZ

        let orthogonal axis =
            axis - forward * Vector3.Dot(axis, forward)

        let up = Vector3.TransformNormal(Vector3.UnitY, matrix) |> orthogonal
        // A collapsed up axis can coincide with forward even when forward is vertical.
        let fallback =
            if abs forward.Y < 0.999f then
                Vector3.UnitY
            else
                Vector3.UnitZ

        struct (forward, unitOr (orthogonal fallback |> Vector3.Normalize) up)

    let internal headRadius (modelHeight: float32) (headY: float32) (rig: PortraitLandmarks) =
        let baseRadius = max 0.01f (modelHeight * 0.095f)
        // Cap height-derived head radius by eye-to-head anatomy so tall wings/accessories do not inflate it.
        if rig.LeftEye >= 0 && rig.RightEye >= 0 && rig.EyeCenter.Y > headY + 0.05f then
            min baseRadius ((rig.EyeCenter.Y - headY) * 3.3f)
        else
            baseRadius

    let internal multiplyMorphRgb (weight: float32) (diffuse: Vector4) (texture: Vector4) =
        let rgb (value: Vector4) = Vector3(value.X, value.Y, value.Z)

        Vector3.Lerp(Vector3.One, rgb diffuse, weight)
        * Vector3.Lerp(Vector3.One, rgb texture, weight)

    /// Owned diagnostic arrays from one submission. Samples contain RGB24/material and height word pairs.
    type Capture =
        {
            Columns: int
            Rows: int
            Samples: uint32 array
            Cells: uint32 array
        }

    module private NativeLifetime =
        [<DllImport("galatea-avatar-gpu")>]
        extern void avatar_gpu_destroy(nativeint renderer)

    type internal Handle(value: nativeint) =
        inherit SafeHandle(0n, true)
        do base.SetHandle(value)
        override this.IsInvalid = this.handle = 0n

        override this.ReleaseHandle() =
            NativeLifetime.avatar_gpu_destroy this.handle
            true


    [<Struct; StructLayout(LayoutKind.Sequential)>]
    [<NoComparison>]
    type internal Float8 =
        {
            Low: Vector4
            High: Vector4
        }

        static member From(values: float32 array, offset: int) =
            {
                Low = Vector4(values.AsSpan(offset, 4))
                High = Vector4(values.AsSpan(offset + 4, 4))
            }

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    [<NoComparison>]
    type internal AvatarMaterialDesc =
        {
            First: int
            Count: int
            Texture: int
            Sphere: int
            SphereMode: int
            ToonTexture: int
            Profiled: int
            Diffuse: Vector4
            Specular: Vector3
            Shininess: float32
            Ambient: Vector3
            Surface: Float8
            Pbr: Float8
            Layers: Float8
            Shade: Float8
            AnimeLow: Float8
            AnimeHigh: Float8
            Region: int
            FringeCount: int
            AlphaPolicy: int
            AlphaCutoff: float32
            CullMode: int
            RenderQueue: int
            ShadeColor: Vector3
            ShadeShift: float32
            ShadeToony: float32
            MatcapFactor: Vector3
            AuthoredShading: int
            AuthoredCompositing: int
            OutlineMode: int
            OutlineWidth: float32
            OutlineLightingMix: float32
        }

    [<Struct; StructLayout(LayoutKind.Sequential); NoComparison>]
    type internal MaterialFactors =
        {
            mutable Mul: Vector4
            mutable Add: Vector4
            mutable Color: Vector4
            mutable Shade: Vector4
            mutable Outline: Vector4
            mutable Matcap: Vector4
            mutable UvTransform: Vector4
        }

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    [<NoComparison>]
    type internal AvatarFrameDescriptor =
        val mutable Target: Vector3
        val mutable Distance: float32
        val mutable Yaw: float32
        val mutable Pitch: float32
        val mutable PixelAspect: float32
        val mutable Zoom: float32
        val mutable FarPlane: float32
        val mutable ModelHeight: float32
        val mutable ShadowScale: float32
        val mutable HeadPosition: Vector3
        val mutable HeadRadius: float32
        val mutable HeadForward: Vector3
        val mutable ProjectionY: float32
        val mutable HeadUp: Vector3

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private AvatarAsset =
        {
            Name: nativeint
            Data: nativeint
            Size: unativeint
        }

    module private Native =
        [<Literal>]
        let Library = "galatea-avatar-gpu"

        [<DllImport(Library)>]
        extern nativeint avatar_gpu_create_from_assets_v5(
            [<In>] AvatarAsset[] assets,
            int assetCount,
            int textures,
            int materials,
            [<MarshalAs(UnmanagedType.LPUTF8Str)>] string selection,
            [<Out>] byte[] error,
            int capacity
        )

        [<DllImport(Library)>]
        extern nativeint avatar_gpu_description(Handle renderer)

        [<DllImport(Library)>]
        extern nativeint avatar_gpu_error(Handle renderer)

        [<DllImport(Library)>]
        extern float32 avatar_gpu_anisotropy(Handle renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_visuals(
            Handle renderer,
            int outputKind,
            uint32 colorMode,
            uint32 backdrop,
            uint32 foreground
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_is_software(Handle renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_mesh(Handle renderer, int vertices, int[] indices, int count)

        [<DllImport(Library)>]
        extern int avatar_gpu_skinning(
            Handle renderer,
            uint32[] rest,
            int vertices,
            uint32[] morphs,
            int entries,
            int bones,
            int morphCount
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_pose(Handle renderer, float32[] pose, int count)

        [<DllImport(Library)>]
        extern int avatar_gpu_texture(Handle renderer, int index, int width, int height, [<In>] byte[] rgba)

        [<DllImport(Library)>]
        extern int avatar_gpu_material(Handle renderer, int index, AvatarMaterialDesc& descriptor)

        [<DllImport(Library)>]
        extern int avatar_gpu_lighting(Handle renderer, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_post(Handle renderer, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_material_morph(Handle renderer, int index, MaterialFactors& factors)

        [<DllImport(Library)>]
        extern int avatar_gpu_roughness(Handle renderer, int index, int width, int height, byte[] values)

        [<DllImport(Library)>]
        extern int avatar_gpu_sdf_map(Handle renderer, int index, int width, int height, byte[] values)

        [<DllImport(Library)>]
        extern int avatar_gpu_normal_map(Handle renderer, int index, int width, int height, [<In>] byte[] rgba)

        [<DllImport(Library)>]
        extern void avatar_gpu_reset(Handle renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_cells(
            Handle renderer,
            int columns,
            int rows,
            [<In>] AvatarFrameDescriptor& parameters
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_wait_cells(Handle renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_cells(Handle renderer, [<Out>] uint32[] cells, unativeint bytes)

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_capture(
            Handle renderer,
            int columns,
            int rows,
            [<In>] AvatarFrameDescriptor& parameters
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_graphics(
            Handle renderer,
            int columns,
            int rows,
            int width,
            int height,
            [<In>] AvatarFrameDescriptor& parameters
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_pixels(
            Handle renderer,
            int width,
            int height,
            [<In>] AvatarFrameDescriptor& parameters
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_pixels(Handle renderer, [<Out>] uint32[] samples, unativeint bytes)

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_capture(
            Handle renderer,
            [<Out>] uint32[] cells,
            unativeint bytes,
            [<Out>] uint32[] samples,
            unativeint sampleBytes
        )

        [<DllImport(Library)>]
        extern void avatar_gpu_cancel_cells(Handle renderer)

    let internal nativeEntryPoint = nameof Native.avatar_gpu_create_from_assets_v5

    /// Graphics pixels cover each cell at its reported pixel size, scaled down uniformly to fit
    /// 8,388,608 pixels and 8192 pixels per side.
    let private graphicsOutputSizeFor maximumPixels columns rows (cellPixelWidth: int) (cellPixelHeight: int) =
        let width = int64 columns * int64 (Math.Clamp(cellPixelWidth, 1, 128))
        let height = int64 rows * int64 (Math.Clamp(cellPixelHeight, 1, 255))

        let scale =
            [
                1.0
                sqrt (float (min 8_388_608 maximumPixels) / float (width * height))
                8192.0 / float width
                8192.0 / float height
            ]
            |> List.min

        if scale >= 1.0 then
            int width, int height
        else
            max 1 (int (float width * scale)), max 1 (int (float height * scale))

    let graphicsOutputSize columns rows cellPixelWidth cellPixelHeight =
        graphicsOutputSizeFor 8_388_608 columns rows cellPixelWidth cellPixelHeight

    let private nativeText (handle: Handle) read =
        let text =
            Marshal.PtrToStringUTF8(read handle)
            |> Option.ofObj
            |> Option.defaultValue "Unknown GPU error."

        GC.KeepAlive handle
        text

    let internal decodeError (error: byte array) =
        let terminator = Array.IndexOf(error, 0uy)
        let length = if terminator < 0 then error.Length else terminator
        Encoding.UTF8.GetString(error, 0, length)

    let internal createWithAssets (assets: (string * byte array) array) textureCount materialCount selection =
        let pins = ResizeArray<GCHandle>(assets.Length * 2)

        let pin (bytes: byte array) =
            let handle = GCHandle.Alloc(bytes, GCHandleType.Pinned)
            pins.Add handle
            handle.AddrOfPinnedObject()

        try
            let table =
                assets
                |> Array.map (fun (name, bytes) ->
                    {
                        Name = pin (Encoding.UTF8.GetBytes(name + "\u0000"))
                        Data = pin bytes
                        Size = unativeint bytes.Length
                    })

            let error = Array.zeroCreate<byte> 4096

            let pointer =
                try
                    Native.avatar_gpu_create_from_assets_v5 (
                        table,
                        table.Length,
                        textureCount,
                        materialCount,
                        selection,
                        error,
                        error.Length
                    )
                with
                | :? DllNotFoundException as error ->
                    raise (
                        InvalidOperationException(
                            "Avatar GPU libraries are unavailable. Run dotnet run --project tools/Build -- --target avatar-native, then rebuild Galatea.",
                            error
                        )
                    )
                | :? EntryPointNotFoundException as error ->
                    raise (
                        InvalidOperationException(
                            "Avatar GPU library is incompatible. Run dotnet run --project tools/Build -- --target avatar-native, then rebuild Galatea.",
                            error
                        )
                    )

            if pointer = 0n then
                invalidOp ("GPU renderer: " + decodeError error)

            new Handle(pointer)
        finally
            for handle in pins do
                handle.Free()

    let private create textureCount materialCount selection =
        GlyphCatalog.validate ()

        let assets =
            AvatarAssets.gpuNames ()
            |> List.map (fun name -> name, AvatarAssets.read ("avatar/shaders/" + name))
            |> List.toArray

        createWithAssets assets textureCount materialCount selection

    let private check (handle: Handle) result =
        if result = 0 then
            invalidOp ("GPU renderer: " + nativeText handle Native.avatar_gpu_error)

    /// Create, render, reset, and dispose each instance on its owning thread.
    type Renderer(model: Model, ?gpu: string, ?materialProfile: string, ?bounds: Vector3 array) =
        do
            if model.Materials.Length < 1 || model.Materials.Length > Model.maximumMaterials then
                invalidArg "model" ($"Avatar models require 1 to {Model.maximumMaterials} materials.")

        let owner = Environment.CurrentManagedThreadId

        let requireOwner () =
            if Environment.CurrentManagedThreadId <> owner then
                invalidOp "The GPU renderer must be used and disposed on its creating thread."

        let modelHeight = model.Height
        let paletteCount = BindLayout.count model.Bones.Length model.BindLayout
        let morphCount = model.Morphs.Length

        let poseData =
            let data = Array.zeroCreate<float32>(4 + paletteCount * 20 + morphCount)
            data[0] <- float32 paletteCount
            data

        let sdefBones =
            let seen = Collections.Generic.HashSet<int>()

            for i = 0 to model.Vertices.Length - 1 do
                let v = model.Vertices[i]

                if v.Sdef.IsSome then
                    for j = 0 to v.Bones.Length - 1 do
                        seen.Add v.Bones[j] |> ignore

            let arr = Array.zeroCreate<int> seen.Count
            seen.CopyTo arr
            arr

        let materialMorphs = model.Morphs |> Array.map Morph.materials

        let materialRules =
            model.Rig.ExpressionRules
            |> Array.filter (fun r -> r.MaterialColorBinds.Length > 0 || r.TextureTransformBinds.Length > 0)

        let hasMaterialMorphs =
            materialRules.Length > 0 || Array.exists (Array.isEmpty >> not) materialMorphs

        let baseFactors =
            model.Materials
            |> Array.map (fun m ->
                let shade, matcap, uv =
                    match m.Surface with
                    | MaterialSurface.AuthoredMToon t -> t.ShadeColor, t.MatcapFactor, t.UvTransform
                    | MaterialSurface.PmxInferred -> Vector3.One, Vector3.One, MToon.identityUv

                let d = m.Diffuse

                {
                    Mul = Vector4(Vector3.One, d.W)
                    Add = Vector4.Zero
                    Color = Vector4(MToon.linear d.X, MToon.linear d.Y, MToon.linear d.Z, d.W)
                    Shade = Vector4(shade, 0.f)
                    Outline = m.EdgeColor
                    Matcap = Vector4(matcap, 0.f)
                    UvTransform = uv
                })

        let materialFactors = Array.copy baseFactors
        let morphDiffMulA = Array.create baseFactors.Length 1.f
        let morphDiffAddA = Array.zeroCreate<float32> baseFactors.Length
        let morphTexMulA = Array.create baseFactors.Length 1.f
        let morphTexAddA = Array.zeroCreate<float32> baseFactors.Length

        // The native descriptor starts with identity UVs, even on a static material.
        let mutable materialMorphDirty =
            materialRules.Length > 0
            || Array.exists (fun f -> f.UvTransform <> MToon.identityUv) baseFactors

        let headBone, face, headLandmark, headRadiusBase =
            match model.Portrait with
            | Some rig ->
                let anchor = model.Bones[rig.Head].Position
                let radius = headRadius modelHeight anchor.Y rig
                rig.Head, anchor, Vector3(rig.EyeCenter.X, rig.EyeCenter.Y, anchor.Z), radius
            | None ->
                let anchor = Camera.faceAnchor model
                -1, anchor, anchor, 0.f

        let fullBounds =
            match bounds with
            | Some b when b.Length = 8 -> b
            | _ -> Camera.fullBounds model

        let handle, description, isSoftware, anisotropy =
            Array.iter TextureImage.validateBuffer model.Textures

            let textures, materials =
                // The caller owns the model's pixels, including opaque-only sources.
                Model.prepareTextures (Model.textureBudget model) (fun _ -> true) model.Textures model.Materials

            let model =
                { model with
                    Textures = textures
                    Materials = materials
                }

            let palette = BindLayout.restPalette model.BindLayout
            let posed = Skinning.restVertices palette model.Vertices

            let profile =
                MaterialProfile.loadRest { model with Vertices = posed } materialProfile

            let handle = create model.Textures.Length model.Materials.Length (defaultArg gpu "")
            let check result = check handle result

            try
                let isSoftware = Native.avatar_gpu_is_software handle <> 0

                Native.avatar_gpu_mesh (
                    handle,
                    model.Vertices.Length,
                    profile.UploadIndices,
                    profile.UploadIndices.Length
                )
                |> check

                for i in 0 .. model.Textures.Length - 1 do
                    let texture = model.Textures[i]

                    Native.avatar_gpu_texture (handle, i, texture.Width, texture.Height, texture.Rgba)
                    |> check

                for i in 0 .. model.Materials.Length - 1 do
                    let material = model.Materials[i]
                    let c = material.Diffuse

                    let specular, ambient = material.Specular, material.Ambient

                    let authored =
                        match material.Surface with
                        | MaterialSurface.PmxInferred -> None
                        | MaterialSurface.AuthoredMToon settings -> Some settings

                    let value project fallback =
                        authored |> Option.map project |> Option.defaultValue fallback

                    let policy, cutoff =
                        match value _.AlphaPolicy AlphaPolicy.Inferred with
                        | AlphaPolicy.Inferred -> 0, 0.995f
                        | AlphaPolicy.Opaque -> 1, 0.f
                        | AlphaPolicy.Mask cutoff -> 2, cutoff
                        | AlphaPolicy.Blend -> 3, 0.f
                        | AlphaPolicy.BlendWithDepth -> 4, 0.f

                    let defaultCull =
                        if material.DoubleSided then
                            CullMode.None
                        else
                            CullMode.Back

                    let cull =
                        match value _.CullMode defaultCull with
                        | CullMode.None -> 0
                        | CullMode.Front -> 1
                        | CullMode.Back -> 2

                    let outline, width =
                        match value _.Outline OutlineMode.Pmx with
                        | OutlineMode.Pmx -> 0, 0.f
                        | OutlineMode.None -> 1, 0.f
                        | OutlineMode.World width -> 2, width
                        | OutlineMode.Screen width -> 3, width

                    let enabled = if outline = 0 then material.EdgeEnabled else width > 0.f
                    let size = if outline = 0 then material.EdgeSize else 1.f

                    let edge =
                        if enabled then
                            Math.Clamp(material.EdgeColor.W * size, 0.f, 1.f)
                        else
                            0.f

                    let rawEdgeSize = if enabled then Math.Clamp(size, 0.f, 4.f) else 0.f

                    let edgeAlpha =
                        if enabled then
                            Math.Clamp(material.EdgeColor.W, 0.f, 1.f)
                        else
                            0.f

                    let settings = Array.tryItem i profile.Materials

                    let block project offset =
                        match settings with
                        | Some value -> Float8.From(project value, offset)
                        | None -> Unchecked.defaultof<Float8>

                    let mutable descriptor =
                        {
                            AlphaPolicy = policy
                            AlphaCutoff = cutoff
                            CullMode = cull
                            RenderQueue = value _.RenderQueue 2000
                            ShadeColor = value _.ShadeColor Vector3.One
                            ShadeShift = value _.ShadeShift 0.f
                            ShadeToony = value _.ShadeToony 0.f
                            MatcapFactor = value _.MatcapFactor Vector3.One
                            AuthoredShading = if authored.IsSome then 1 else 0
                            AuthoredCompositing = if value _.AuthoredCompositing false then 1 else 0
                            OutlineMode = outline
                            OutlineWidth = width
                            OutlineLightingMix = value _.OutlineLightingMixFactor 0.f
                            First = material.First
                            Count = material.Count
                            Texture = material.Texture
                            Sphere = material.SphereTexture
                            SphereMode = material.SphereMode
                            // Binding 4 is a UV shade map for MToon and a lighting ramp for PMX.
                            ToonTexture = value _.ShadeTexture material.ToonTexture
                            Profiled = if settings.IsSome then 1 else 0
                            Diffuse = c
                            Specular = specular
                            Shininess = material.Shininess
                            Ambient = ambient
                            Surface =
                                {
                                    Low =
                                        Vector4(
                                            (if cull = 2 then 0.f else 1.f),
                                            settings |> Option.map _.SeeThrough |> Option.defaultValue 0.f,
                                            rawEdgeSize,
                                            edgeAlpha
                                        )
                                    High =
                                        Vector4(edge, material.EdgeColor.X, material.EdgeColor.Y, material.EdgeColor.Z)
                                }
                            Pbr = block _.Surface 0
                            Layers = block _.Layers 0
                            Shade = block _.Toon 0
                            AnimeLow = block _.Anime 0
                            AnimeHigh = block _.Anime 8
                            Region =
                                settings
                                |> Option.map _.Region
                                |> Option.defaultValue MaterialProfile.DrawRegion.Ordinary
                                |> MaterialProfile.regionCode
                            FringeCount = settings |> Option.map _.FringeCount |> Option.defaultValue 0
                        }

                    Native.avatar_gpu_material (handle, i, &descriptor) |> check

                let vCount = model.Vertices.Length

                for i = 0 to vCount - 1 do
                    let v = model.Vertices[i]

                    if v.Bones.Length > 4 || v.Bones.Length <> v.Weights.Length then
                        invalidArg "model" "GPU skinning requires one to four bone influences per vertex."

                    if v.Sdef.IsSome && v.Bones.Length <> 2 then
                        invalidArg "model" "SDEF requires two bone influences."

                // Flat CSR Morph construction: zero per-vertex ResizeArray allocations.
                let morphCounts = Array.zeroCreate<int> vCount

                for m = 0 to model.Morphs.Length - 1 do
                    let morph = model.Morphs[m]

                    for k = 0 to (Morph.vertices morph).Length - 1 do
                        let struct (vertex, _) = (Morph.vertices morph)[k]
                        morphCounts[vertex] <- morphCounts[vertex] + 1

                    for struct (vertex, _) in Morph.normals morph do
                        morphCounts[vertex] <- morphCounts[vertex] + 1

                    for k = 0 to (Morph.uvs morph).Length - 1 do
                        let struct (vertex, _) = (Morph.uvs morph)[k]
                        morphCounts[vertex] <- morphCounts[vertex] + 1

                let morphStarts = Array.zeroCreate<int> vCount
                let mutable count = 0

                for i = 0 to vCount - 1 do
                    morphStarts[i] <- count
                    count <- count + morphCounts[i]

                let morphCursors = Array.copy morphStarts

                let morphs =
                    if count = 0 then
                        Array.zeroCreate<uint32> 4
                    else
                        Array.zeroCreate<uint32>(count * 4)

                let bits = BitConverter.SingleToUInt32Bits

                let writeDeltas tag (offsets: struct (int * Vector3) array) =
                    for struct (vertex, delta) in offsets do
                        let dst = morphCursors[vertex] * 4
                        morphCursors[vertex] <- morphCursors[vertex] + 1
                        morphs[dst] <- bits delta.X
                        morphs[dst + 1] <- bits delta.Y
                        morphs[dst + 2] <- bits delta.Z
                        morphs[dst + 3] <- tag

                for m = 0 to model.Morphs.Length - 1 do
                    writeDeltas (uint32 m) (Morph.vertices model.Morphs[m])
                    writeDeltas (uint32 m ||| 0x40000000u) (Morph.normals model.Morphs[m])

                for m = 0 to model.Morphs.Length - 1 do
                    let uvOffsets = (Morph.uvs model.Morphs[m])

                    for k = 0 to uvOffsets.Length - 1 do
                        let struct (vertex, uvDelta) = uvOffsets[k]
                        let dst = morphCursors[vertex] * 4
                        morphCursors[vertex] <- morphCursors[vertex] + 1
                        morphs[dst] <- bits uvDelta.X
                        morphs[dst + 1] <- bits uvDelta.Y
                        morphs[dst + 2] <- bits 0.f
                        morphs[dst + 3] <- uint32 m ||| 0x80000000u

                // Position-welded outline normals via flat linked hash buckets (zero ResizeArray heap churn).
                let weldScale = 2000.f / max 0.01f model.Height
                let keyX = Array.zeroCreate<int> vCount
                let keyY = Array.zeroCreate<int> vCount
                let keyZ = Array.zeroCreate<int> vCount
                let mutable bucketCap = 16

                while bucketCap < vCount * 2 && bucketCap < (1 <<< 20) do
                    bucketCap <- bucketCap <<< 1

                let bucketMask = bucketCap - 1
                let bucketHead = Array.create bucketCap -1
                let nextInBucket = Array.create vCount -1

                let weldHash kx ky kz =
                    ((kx * 73856093) ^^^ (ky * 19349663) ^^^ (kz * 83492791)) &&& bucketMask

                for i = vCount - 1 downto 0 do
                    let p = posed[i].Position
                    let kx = int (MathF.Round(p.X * weldScale))
                    let ky = int (MathF.Round(p.Y * weldScale))
                    let kz = int (MathF.Round(p.Z * weldScale))
                    keyX[i] <- kx
                    keyY[i] <- ky
                    keyZ[i] <- kz
                    let h = weldHash kx ky kz
                    nextInBucket[i] <- bucketHead[h]
                    bucketHead[h] <- i

                let packOctNormal (n: Vector3) =
                    let lenSq = n.LengthSquared()

                    let unit =
                        if lenSq > 1e-8f then
                            Vector3.Normalize n
                        else
                            -Vector3.UnitZ

                    let invL1 = 1.f / max 1e-6f (abs unit.X + abs unit.Y + abs unit.Z)
                    let mutable ox = unit.X * invL1
                    let mutable oy = unit.Y * invL1

                    if unit.Z < 0.f then
                        let tx = (1.f - abs oy) * (if ox >= 0.f then 1.f else -1.f)
                        let ty = (1.f - abs ox) * (if oy >= 0.f then 1.f else -1.f)
                        ox <- tx
                        oy <- ty

                    let qx = int (MathF.Round(Math.Clamp(ox, -1.f, 1.f) * 32767.f)) &&& 0xFFFF
                    let qy = int (MathF.Round(Math.Clamp(oy, -1.f, 1.f) * 32767.f)) &&& 0xFFFF
                    let packed = uint32 qx ||| (uint32 qy <<< 16)
                    if packed = 0u then 1u else packed

                let rest = Array.zeroCreate<uint32>(vCount * 32)

                let packVertexRange startIdx endIdx =
                    for i = startIdx to endIdx do
                        let v = model.Vertices[i]
                        let offset = i * 32
                        let kx, ky, kz = keyX[i], keyY[i], keyZ[i]
                        let mutable smoothSum = posed[i].Normal
                        let mutable j = bucketHead[weldHash kx ky kz]
                        let mutable matched = 0

                        while j >= 0 && matched < 16 do
                            if keyX[j] = kx && keyY[j] = ky && keyZ[j] = kz then
                                matched <- matched + 1

                                if j <> i then
                                    let nj = posed[j].Normal

                                    if Vector3.Dot(posed[i].Normal, nj) > -0.15f then
                                        smoothSum <- smoothSum + nj

                            j <- nextInBucket[j]

                        rest[offset] <- bits v.Position.X
                        rest[offset + 1] <- bits v.Position.Y
                        rest[offset + 2] <- bits v.Position.Z
                        rest[offset + 3] <- bits v.EdgeScale
                        rest[offset + 4] <- bits v.Normal.X
                        rest[offset + 5] <- bits v.Normal.Y
                        rest[offset + 6] <- bits v.Normal.Z
                        // Undo the rest normal transform before the compute pass applies the full palette.
                        if palette.Length > 0 then
                            let m = BindLayout.blend palette v

                            smoothSum <-
                                Vector3.TransformNormal(smoothSum, Matrix4x4.Transpose m)
                                |> SpringMath.direction v.Normal

                        rest[offset + 7] <- packOctNormal smoothSum

                        for bSlot = 0 to v.Bones.Length - 1 do
                            rest[offset + 8 + bSlot] <- uint32 v.Bones[bSlot]
                            rest[offset + 12 + bSlot] <- bits v.Weights[bSlot]

                        rest[offset + 16] <- uint32 morphStarts[i]
                        rest[offset + 17] <- uint32 morphCounts[i]
                        rest[offset + 18] <- bits v.UV.X
                        rest[offset + 19] <- bits v.UV.Y

                        match v.Sdef with
                        | Some sdef ->
                            let c0, c1 = Skinning.controls sdef v.Weights[0]
                            rest[offset + 20] <- bits sdef.Center.X
                            rest[offset + 21] <- bits sdef.Center.Y
                            rest[offset + 22] <- bits sdef.Center.Z
                            rest[offset + 23] <- bits 1.f
                            rest[offset + 24] <- bits c0.X
                            rest[offset + 25] <- bits c0.Y
                            rest[offset + 26] <- bits c0.Z
                            rest[offset + 28] <- bits c1.X
                            rest[offset + 29] <- bits c1.Y
                            rest[offset + 30] <- bits c1.Z
                        | None -> ()

                if vCount < 8192 then
                    packVertexRange 0 (vCount - 1)
                else
                    let chunkSize = 8192
                    let chunks = (vCount + chunkSize - 1) / chunkSize

                    Parallel.For(
                        0,
                        chunks,
                        fun c ->
                            let s = c * chunkSize
                            packVertexRange s (min vCount (s + chunkSize) - 1)
                    )
                    |> ignore

                Native.avatar_gpu_skinning (
                    handle,
                    rest,
                    model.Vertices.Length,
                    morphs,
                    count,
                    paletteCount,
                    morphCount
                )
                |> check

                Native.avatar_gpu_lighting (handle, profile.Lighting) |> check
                Native.avatar_gpu_post (handle, profile.Post) |> check

                for material in profile.Materials do
                    match material.Roughness with
                    | None -> ()
                    | Some map ->
                        Native.avatar_gpu_roughness (handle, material.Index, map.Width, map.Height, map.Samples)
                        |> check

                    match material.Normal with
                    | None -> ()
                    | Some map ->
                        TextureImage.validateBuffer map

                        Native.avatar_gpu_normal_map (handle, material.Index, map.Width, map.Height, map.Rgba)
                        |> check

                    match material.Sdf with
                    | None -> ()
                    | Some map ->
                        Native.avatar_gpu_sdf_map (handle, material.Index, map.Width, map.Height, map.Samples)
                        |> check

                let description = nativeText handle Native.avatar_gpu_description
                let anisotropy = Native.avatar_gpu_anisotropy handle
                handle, description, isSoftware, anisotropy
            with _ ->
                handle.Dispose()
                reraise ()

        let check result = check handle result
        let mutable disposed = false

        let applyMaterialRule (rule: ExpressionRule) (w: float32) =
            // Accumulate differences from the authored linear colors, independent
            // of expression order. Only diffuse has an alpha channel in VRM.
            for bind in rule.MaterialColorBinds do
                let start = baseFactors[bind.Material]
                let f = &materialFactors[bind.Material]
                let t = bind.TargetValue

                match bind.BindType with
                | MaterialColorType.Color -> f.Color <- f.Color + (t - start.Color) * w
                | MaterialColorType.ShadeColor -> f.Shade <- f.Shade + (t - start.Shade) * w
                | MaterialColorType.OutlineColor -> f.Outline <- f.Outline + (t - start.Outline) * w
                | MaterialColorType.MatcapColor -> f.Matcap <- f.Matcap + (t - start.Matcap) * w

            for bind in rule.TextureTransformBinds do
                let f = &materialFactors[bind.Material]
                let target = Vector4(bind.Scale, bind.Offset.X, bind.Offset.Y)
                f.UvTransform <- f.UvTransform + (target - baseFactors[bind.Material].UvTransform) * w

        let updateMaterialMorphs (weights: float32 array) =
            if hasMaterialMorphs || materialMorphDirty then
                let mutable anyActive = false

                for m in 0 .. weights.Length - 1 do
                    if weights[m] > 0.f && materialMorphs[m].Length > 0 then
                        anyActive <- true

                for rule in materialRules do
                    if weights[rule.MorphIndex] > 0.f then
                        anyActive <- true

                if anyActive || materialMorphDirty then
                    Array.Copy(baseFactors, materialFactors, baseFactors.Length)

                    for i in 0 .. materialFactors.Length - 1 do
                        morphDiffMulA[i] <- 1.f
                        morphDiffAddA[i] <- 0.f
                        morphTexMulA[i] <- 1.f
                        morphTexAddA[i] <- 0.f

                    if anyActive then
                        for m in 0 .. weights.Length - 1 do
                            let w = weights[m]

                            if w > 0.f then
                                for mo in materialMorphs[m] do
                                    let lo = if mo.Material < 0 then 0 else mo.Material

                                    let hi =
                                        if mo.Material < 0 then
                                            materialFactors.Length - 1
                                        else
                                            mo.Material

                                    for idx in lo..hi do
                                        let f = &materialFactors[idx]

                                        if mo.IsAdditive then
                                            f.Add <- f.Add + (mo.Diffuse + mo.TextureTint) * w
                                            morphDiffAddA[idx] <- morphDiffAddA[idx] + mo.Diffuse.W * w
                                            morphTexAddA[idx] <- morphTexAddA[idx] + mo.TextureTint.W * w
                                        else
                                            let rgb = multiplyMorphRgb w mo.Diffuse mo.TextureTint
                                            f.Mul <- f.Mul * Vector4(rgb, 1.f)
                                            morphDiffMulA[idx] <- morphDiffMulA[idx] * (1.f + (mo.Diffuse.W - 1.f) * w)

                                            morphTexMulA[idx] <-
                                                morphTexMulA[idx] * (1.f + (mo.TextureTint.W - 1.f) * w)

                        for rule in materialRules do
                            let w = weights[rule.MorphIndex]

                            if w > 0.f then
                                applyMaterialRule rule w

                        for i in 0 .. materialFactors.Length - 1 do
                            let f = &materialFactors[i]

                            if materialRules.Length > 0 then
                                f.Color <- Vector4.Clamp(f.Color, Vector4.Zero, Vector4.One)
                                f.Shade <- Vector4.Clamp(f.Shade, Vector4.Zero, Vector4.One)
                                f.Outline <- Vector4.Clamp(f.Outline, Vector4.Zero, Vector4.One)
                                f.Matcap <- Vector4.Max(f.Matcap, Vector4.Zero)

                            let effDiffA = Math.Clamp(f.Color.W * morphDiffMulA[i] + morphDiffAddA[i], 0.f, 1.f)

                            f.Mul.W <- effDiffA * morphTexMulA[i]
                            f.Add.W <- effDiffA * morphTexAddA[i]

                    for i in 0 .. materialFactors.Length - 1 do
                        Native.avatar_gpu_material_morph (handle, i, &materialFactors[i]) |> check

                    materialMorphDirty <- anyActive

        let prepare (state: SceneState) (pose: Pose) width height output =
            let pixelAspect = 1.f

            let outputKind =
                match output with
                | AvatarRenderMode.Cell CellDisplay.Chars -> 0
                | AvatarRenderMode.Cell CellDisplay.Braille -> 1
                | AvatarRenderMode.Cell CellDisplay.Pixel -> 2
                | AvatarRenderMode.Graphics -> 3
                | AvatarRenderMode.Sixel -> 4

            let colorMode = if state.Color = StageColor.Mono then 1u else 0u

            Native.avatar_gpu_visuals (handle, outputKind, colorMode, state.BackdropColor, state.ForegroundColor)
            |> check

            let matrices, weights = pose.Matrices, pose.MorphWeights

            if matrices.Length <> paletteCount || weights.Length <> morphCount then
                invalidArg "pose" "Pose dimensions do not match the uploaded model."

            MemoryMarshal.Cast<Matrix4x4, float32>(matrices.AsSpan()).CopyTo(poseData.AsSpan(4))

            for bone in sdefBones do
                let q = Skinning.rotation matrices[bone]
                let offset = 4 + matrices.Length * 16 + bone * 4
                poseData[offset] <- q.X
                poseData[offset + 1] <- q.Y
                poseData[offset + 2] <- q.Z
                poseData[offset + 3] <- q.W

            weights.AsSpan().CopyTo(poseData.AsSpan(4 + matrices.Length * 20))
            Native.avatar_gpu_pose (handle, poseData, poseData.Length) |> check
            updateMaterialMorphs weights

            let target, distance =
                Camera.targetAndDistance face modelHeight fullBounds state width height pixelAspect

            // Camera-adaptive shadow sphere scale maximizes facial shadow texel density in portraits.
            let shadowScale =
                match state.Composition with
                | Composition.Full -> 1.f
                | Composition.UpperBody -> Math.Clamp(0.50f / Math.Clamp(state.Zoom, 0.5f, 1.5f), 0.28f, 0.85f)
                | Composition.Close -> Math.Clamp(0.36f / Math.Clamp(state.Zoom, 0.5f, 1.5f), 0.22f, 0.75f)

            let struct (headPos, headRadius, headFwd, headUp) =
                if headBone >= 0 then
                    let m = pose.HeadTransform
                    let pos = Vector3.Transform(headLandmark, m)
                    let struct (forward, up) = headAxes m
                    struct (pos, headRadiusBase, forward, up)
                else
                    struct (headLandmark, 0.f, -Vector3.UnitZ, Vector3.UnitY)

            AvatarFrameDescriptor(
                Target = target,
                Distance = distance,
                Yaw = state.Yaw,
                Pitch = state.Pitch,
                PixelAspect = pixelAspect,
                Zoom = state.Zoom,
                FarPlane = modelHeight * 100.f,
                ModelHeight = modelHeight,
                ShadowScale = shadowScale,
                HeadPosition = headPos,
                HeadRadius = headRadius,
                HeadForward = headFwd,
                HeadUp = headUp,
                ProjectionY = Camera.projectionY state.Composition
            )

        let requireViewport status =
            if status = viewportUnavailable then
                invalidOp "Avatar viewport exceeds the GPU frame budget or device limits."

            check status

        let checkSubmission status =
            if status = 0 then
                Native.avatar_gpu_cancel_cells handle
                check status

        let waitReadback token =
            GpuCompletion.wait
                (fun () ->
                    let status = Native.avatar_gpu_wait_cells handle

                    if status < 0 then
                        check 0

                    status = 1)
                token
                (TimeSpan.FromSeconds 10.)

        member _.Description = description
        member _.IsSoftware = isSoftware
        member _.Anisotropy = anisotropy

        member internal _.ResetAnimation(reset) =
            requireOwner ()
            ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")
            reset ()
            Native.avatar_gpu_reset handle

        member _.Reset() =
            requireOwner ()
            ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")
            Native.avatar_gpu_reset handle

        member private _.Render
            (state: SceneState, pose: unit -> Pose, columns, rows, capture, token: CancellationToken)
            =
            requireOwner ()
            ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")

            if
                columns < 1
                || rows < 1
                || columns > 1024
                || rows > 1024
                || int64 columns * int64 rows > 262144L
            then
                invalidArg "columns" "Terminal grids require positive dimensions and at most 262144 cells."

            token.ThrowIfCancellationRequested()

            let cellMode =
                match state.Mode with
                | AvatarRenderMode.Cell _ -> state.Mode
                | AvatarRenderMode.Graphics
                | AvatarRenderMode.Sixel -> AvatarRenderMode.Cell CellDisplay.Chars

            let mutable parameters = prepare state (pose ()) (columns * 8) (rows * 16) cellMode

            let submitted =
                if capture then
                    Native.avatar_gpu_submit_capture (handle, columns, rows, &parameters)
                else
                    Native.avatar_gpu_submit_cells (handle, columns, rows, &parameters)

            if submitted = viewportUnavailable then
                RenderedViewport.Unavailable, Array.empty
            else
                checkSubmission submitted
                let frame = new CellFrame(columns, rows)

                try
                    let samples =
                        if capture then
                            Array.zeroCreate<uint32>(columns * rows * 128 * 2)
                        else
                            Array.empty

                    waitReadback token

                    let bytes = unativeint (columns * rows * 20)

                    if capture then
                        Native.avatar_gpu_collect_capture (
                            handle,
                            frame.Buffer,
                            bytes,
                            samples,
                            unativeint (samples.Length * 4)
                        )
                        |> check
                    else
                        Native.avatar_gpu_collect_cells (handle, frame.Buffer, bytes) |> check

                    GC.KeepAlive(handle)
                    RenderedViewport.Frame frame, samples
                with _ ->
                    Native.avatar_gpu_cancel_cells handle
                    (frame :> IDisposable).Dispose()
                    reraise ()

        member this.RenderFrame(state, pose, columns, rows, ?cancellationToken: CancellationToken) =
            this.Render(state, pose, columns, rows, false, defaultArg cancellationToken CancellationToken.None)
            |> fst

        /// Pooled capture and inline payload encoding for Kitty or Sixel graphics frames.
        /// Pixels arrive at `graphicsOutputSize`; cells still use the 8×16 fitting grid for hit-testing.
        member internal _.RenderGraphicsFrame
            (
                state: SceneState,
                pose: unit -> Pose,
                columns: int,
                rows: int,
                cellPixelWidth: int,
                cellPixelHeight: int,
                encodeUtf8: int -> int -> uint32 array -> struct (byte array * int) voption,
                token: CancellationToken,
                ?maximumPixels: int,
                ?graphicsFormat: GraphicsFormat
            ) =
            requireOwner ()
            ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")
            token.ThrowIfCancellationRequested()

            let width, height =
                graphicsOutputSizeFor (defaultArg maximumPixels 8_388_608) columns rows cellPixelWidth cellPixelHeight

            let format =
                match graphicsFormat, state.Mode with
                | Some format, _ -> format
                | None, AvatarRenderMode.Sixel -> GraphicsFormat.SixelDcs
                | None, AvatarRenderMode.Graphics
                | None, AvatarRenderMode.Cell _ -> GraphicsFormat.KittyPng

            let output =
                match format with
                | GraphicsFormat.KittyPng -> AvatarRenderMode.Graphics
                | GraphicsFormat.SixelDcs -> AvatarRenderMode.Sixel

            let mutable parameters = prepare state (pose ()) (columns * 8) (rows * 16) output

            let submitted =
                Native.avatar_gpu_submit_graphics (handle, columns, rows, width, height, &parameters)

            if submitted = viewportUnavailable then
                RenderedViewport.Unavailable
            else
                checkSubmission submitted
                let frame = new CellFrame(columns, rows, graphicsFormat = format)

                try
                    let sampleLen = width * height * 2
                    let rented = ArrayPool<uint32>.Shared.Rent sampleLen

                    try
                        waitReadback token

                        Native.avatar_gpu_collect_capture (
                            handle,
                            frame.Buffer,
                            unativeint (columns * rows * 20),
                            rented,
                            unativeint (sampleLen * 4)
                        )
                        |> check

                        GC.KeepAlive(handle)

                        match encodeUtf8 width height rented with
                        | ValueSome(struct (bytes, length)) -> frame.SetGraphicsUtf8(bytes, length)
                        | ValueNone -> ()

                        RenderedViewport.Frame frame
                    finally
                        ArrayPool<uint32>.Shared.Return rented
                with _ ->
                    Native.avatar_gpu_cancel_cells handle
                    (frame :> IDisposable).Dispose()
                    reraise ()

        /// Pixel output skips glyph matching. The caller must dispose the returned frame.
        member _.RenderPixels(state, pose: unit -> Pose, width, height, ?cancellationToken: CancellationToken) =
            let token = defaultArg cancellationToken CancellationToken.None

            requireOwner ()
            ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")

            if
                width < 8
                || height < 16
                || width > 8192
                || height > 8192
                || width % 8 <> 0
                || height % 16 <> 0
            then
                invalidArg "width" "Pixel viewports require multiples of 8 by 16, up to 8192 per dimension."

            token.ThrowIfCancellationRequested()

            let mutable parameters =
                prepare state (pose ()) width height AvatarRenderMode.Graphics

            let mutable frame: PixelFrame option = None

            try
                Native.avatar_gpu_submit_pixels (handle, width, height, &parameters)
                |> requireViewport

                let owned = new PixelFrame(width, height)
                frame <- Some owned

                waitReadback token

                Native.avatar_gpu_collect_pixels (handle, owned.Buffer, unativeint (width * height * 8))
                |> check

                GC.KeepAlive(handle)
                owned
            with _ ->
                Native.avatar_gpu_cancel_cells handle
                frame |> Option.iter (fun value -> (value :> IDisposable).Dispose())
                reraise ()

        /// Explicit diagnostics only; ordinary rendering never reads back source samples.
        member this.CaptureFrame(state, pose, columns, rows, ?cancellationToken: CancellationToken) =
            let frame, samples =
                this.Render(state, pose, columns, rows, true, defaultArg cancellationToken CancellationToken.None)

            use owned = frame

            match owned with
            | RenderedViewport.Frame cells ->
                {
                    Columns = columns
                    Rows = rows
                    Samples = samples
                    Cells = cells.Words.ToArray()
                }
            | RenderedViewport.Unavailable ->
                raise (InvalidOperationException "Capture exceeds the avatar viewport limits.")

        interface IDisposable with
            member _.Dispose() =
                requireOwner ()

                if not disposed then
                    disposed <- true
                    handle.Dispose()
