namespace Galatea.Avatar

open System
open System.Buffers
open System.IO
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
    /// Owned diagnostic arrays from one submission. Samples contain RGB24/material and height word pairs.
    type Capture =
        { Columns: int
          Rows: int
          Samples: uint32 array
          Cells: uint32 array }

    module private Native =
        [<Literal>]
        let Library = "galatea-avatar-gpu"

        [<DllImport(Library, CharSet = CharSet.Ansi)>]
        extern nativeint avatar_gpu_create_v2(
            [<MarshalAs(UnmanagedType.LPUTF8Str)>] string directory,
            int textures,
            int materials,
            [<MarshalAs(UnmanagedType.LPUTF8Str)>] string selection,
            StringBuilder error,
            int capacity
        )

        [<DllImport(Library)>]
        extern void avatar_gpu_destroy(nativeint renderer)

        [<DllImport(Library)>]
        extern nativeint avatar_gpu_description(nativeint renderer)

        [<DllImport(Library)>]
        extern nativeint avatar_gpu_error(nativeint renderer)

        [<DllImport(Library)>]
        extern float32 avatar_gpu_anisotropy(nativeint renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_glyphs(nativeint renderer, byte[] bytes, int length)

        [<DllImport(Library)>]
        extern int avatar_gpu_glyph_mode(nativeint renderer, int mode)

        [<DllImport(Library)>]
        extern int avatar_gpu_mesh(nativeint renderer, int vertices, int[] indices, int count)

        [<DllImport(Library)>]
        extern int avatar_gpu_skinning_v2(
            nativeint renderer,
            uint32[] rest,
            int vertices,
            uint32[] morphs,
            int entries,
            int bones,
            int morphCount
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_pose(nativeint renderer, float32[] pose, int count)

        [<DllImport(Library)>]
        extern int avatar_gpu_texture(nativeint renderer, int index, int width, int height, [<In>] Rgba32[] rgba)

        [<DllImport(Library)>]
        extern int avatar_gpu_material(
            nativeint renderer,
            int index,
            int first,
            int count,
            int texture,
            float32[] diffuse
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_surface(nativeint renderer, int index, float32[] surface)

        [<DllImport(Library)>]
        extern int avatar_gpu_pmx(nativeint renderer, int index, int sphere, int mode, int toon, float32[] values)

        [<DllImport(Library)>]
        extern int avatar_gpu_lighting_v2(nativeint renderer, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_post(nativeint renderer, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_pbr(nativeint renderer, int index, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_layers(nativeint renderer, int index, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_toon(nativeint renderer, int index, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_anime(nativeint renderer, int index, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_material_morph(nativeint renderer, int index, float32[] factors)

        [<DllImport(Library)>]
        extern int avatar_gpu_roughness(nativeint renderer, int index, int width, int height, byte[] values)

        [<DllImport(Library)>]
        extern int avatar_gpu_sdf_map(nativeint renderer, int index, int width, int height, byte[] values)

        [<DllImport(Library)>]
        extern int avatar_gpu_normal_map(nativeint renderer, int index, int width, int height, [<In>] Rgba32[] rgba)

        [<DllImport(Library)>]
        extern void avatar_gpu_reset(nativeint renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_cells(
            nativeint renderer,
            nativeint vertices,
            int columns,
            int rows,
            float32[] parameters
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_wait_cells(nativeint renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_cells(nativeint renderer, [<Out>] uint32[] cells, unativeint bytes)

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_capture(nativeint renderer, int columns, int rows, float32[] parameters)

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_graphics(
            nativeint renderer,
            int columns,
            int rows,
            int width,
            int height,
            float32[] parameters
        )

        [<DllImport(Library)>]
        extern int avatar_gpu_submit_pixels(nativeint renderer, int width, int height, float32[] parameters)

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_pixels(nativeint renderer, [<Out>] uint32[] samples, unativeint bytes)

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_capture(
            nativeint renderer,
            [<Out>] uint32[] cells,
            unativeint bytes,
            [<Out>] uint32[] samples,
            unativeint sampleBytes
        )

        [<DllImport(Library)>]
        extern void avatar_gpu_cancel_cells(nativeint renderer)

    /// Graphics pixels cover each cell at its reported pixel size, scaled down uniformly to fit
    /// 8,388,608 pixels and 8192 pixels per side.
    let graphicsOutputSize columns rows (cellPixelWidth: int) (cellPixelHeight: int) =
        let width = int64 columns * int64 (Math.Clamp(cellPixelWidth, 1, 128))
        let height = int64 rows * int64 (Math.Clamp(cellPixelHeight, 1, 255))

        let scale =
            [ 1.0
              sqrt (8_388_608.0 / float (width * height))
              8192.0 / float width
              8192.0 / float height ]
            |> List.min

        if scale >= 1.0 then
            int width, int height
        else
            max 1 (int (float width * scale)), max 1 (int (float height * scale))

    type private Handle(value: nativeint) =
        inherit SafeHandle(0n, true)
        do base.SetHandle(value)
        override this.IsInvalid = this.handle = 0n

        override this.ReleaseHandle() =
            Native.avatar_gpu_destroy this.handle
            true

        member this.Pointer = this.DangerousGetHandle()

    let private nativeText pointer =
        Marshal.PtrToStringUTF8 pointer
        |> Option.ofObj
        |> Option.defaultValue "Unknown GPU error."

    let private create (model: Model) selection =
        GlyphCatalog.validate ()
        NativeLibraries.initialize ()
        let error = StringBuilder(4096)

        let pointer =
            try
                Native.avatar_gpu_create_v2 (
                    Path.Combine(NativeLibraries.AssetDirectory, "shaders"),
                    model.Textures.Length,
                    model.Materials.Length,
                    selection,
                    error,
                    error.Capacity
                )
            with
            | :? DllNotFoundException
            | :? EntryPointNotFoundException ->
                invalidOp
                    "Avatar GPU libraries are unavailable. Run dotnet run --project tools/Build -- --target avatar-native, then rebuild Galatea.App."

        if pointer = 0n then
            invalidOp ("GPU renderer: " + error.ToString())

        new Handle(pointer)

    /// One worker owns this renderer; calls may move between threads.
    type Renderer
        (
            model: Model,
            ?gpu: string,
            ?materialProfile: string,
            ?fontPath: string,
            ?glyphMode: AvatarGlyphMode,
            ?bounds: Vector3 array
        ) =
        do
            if model.Materials.Length < 1 || model.Materials.Length > Model.maximumMaterials then
                invalidArg "model" (sprintf "Avatar models require 1 to %d materials." Model.maximumMaterials)

        let gate = obj ()
        let profile = MaterialProfile.load model materialProfile

        let customAtlasBytes =
            fontPath
            |> Option.map (fun custom ->
                FontAtlas.loadBytes
                    (Path.Combine(NativeLibraries.AssetDirectory, "shaders", "glyphs.bin"))
                    (Some custom))

        let handle = create model (Option.defaultValue "" gpu)

        let poseData =
            Array.zeroCreate<float32> (4 + model.Bones.Length * 20 + model.Morphs.Length)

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

        let headBone =
            model.Bones
            |> Array.tryFindIndex (fun b -> b.Name = "頭")
            |> Option.defaultValue -1

        let hasMaterialMorphs =
            model.Morphs |> Array.exists (fun m -> m.MaterialOffsets.Length > 0)

        let materialFactors =
            Array.init model.Materials.Length (fun i ->
                [| 1.f; 1.f; 1.f; model.Materials[i].Diffuse.W; 0.f; 0.f; 0.f; 0.f |])

        let morphDiffMulA = Array.create model.Materials.Length 1.f
        let morphDiffAddA = Array.zeroCreate<float32> model.Materials.Length
        let morphTexMulA = Array.create model.Materials.Length 1.f
        let morphTexAddA = Array.zeroCreate<float32> model.Materials.Length

        let mutable materialMorphDirty = false
        let face = Camera.faceAnchor model

        let fullBounds =
            match bounds with
            | Some b when b.Length = 8 -> b
            | _ -> Camera.fullBounds model

        let headLandmark =
            let leftEye = model.Bones |> Array.tryFind (fun b -> b.Name = "左目")
            let rightEye = model.Bones |> Array.tryFind (fun b -> b.Name = "右目")
            let bothEyes = model.Bones |> Array.tryFind (fun b -> b.Name = "両目")

            match leftEye, rightEye, bothEyes with
            | Some l, Some r, _ ->
                Vector3((l.Position.X + r.Position.X) * 0.5f, (l.Position.Y + r.Position.Y) * 0.5f, face.Z)
            | _, _, Some c -> Vector3(c.Position.X, c.Position.Y, face.Z)
            | _ -> face + Vector3(0.f, model.Height * 0.052f, 0.f)

        let mutable disposed = false
        let mutable currentGlyphMode = defaultArg glyphMode AvatarGlyphMode.Full

        let check result =
            if result = 0 then
                invalidOp ("GPU renderer: " + nativeText (Native.avatar_gpu_error handle.Pointer))

        do
            try
                match customAtlasBytes with
                | Some bytes -> Native.avatar_gpu_glyphs (handle.Pointer, bytes, bytes.Length) |> check
                | None -> ()

                match glyphMode with
                | Some AvatarGlyphMode.Braille -> Native.avatar_gpu_glyph_mode (handle.Pointer, 1) |> check
                | _ -> ()

                Native.avatar_gpu_mesh (handle.Pointer, model.Vertices.Length, model.Indices, model.Indices.Length)
                |> check

                // Zero-copy struct upload directly from Rgba32[]; no temporary byte[] allocation.
                for i in 0 .. model.Textures.Length - 1 do
                    let texture = model.Textures[i]

                    Native.avatar_gpu_texture (handle.Pointer, i, texture.Width, texture.Height, texture.Pixels)
                    |> check

                for i in 0 .. model.Materials.Length - 1 do
                    let material = model.Materials[i]
                    let c = material.Diffuse

                    Native.avatar_gpu_material (
                        handle.Pointer,
                        i,
                        material.First,
                        material.Count,
                        material.Texture,
                        [| c.X; c.Y; c.Z; c.W |]
                    )
                    |> check

                    let specular, ambient = material.Specular, material.Ambient

                    Native.avatar_gpu_pmx (
                        handle.Pointer,
                        i,
                        material.SphereTexture,
                        material.SphereMode,
                        material.ToonTexture,
                        [| specular.X
                           specular.Y
                           specular.Z
                           material.Shininess
                           ambient.X
                           ambient.Y
                           ambient.Z |]
                    )
                    |> check

                    let edge =
                        if material.EdgeEnabled then
                            Math.Clamp(material.EdgeColor.W * material.EdgeSize, 0.f, 1.f)
                        else
                            0.f

                    let rawEdgeSize =
                        if material.EdgeEnabled then
                            Math.Clamp(material.EdgeSize, 0.f, 4.f)
                        else
                            0.f

                    let edgeAlpha =
                        if material.EdgeEnabled then
                            Math.Clamp(material.EdgeColor.W, 0.f, 1.f)
                        else
                            0.f

                    let seeThrough =
                        profile.Materials
                        |> Array.tryFind (fun m -> m.Index = i)
                        |> Option.map _.SeeThrough
                        |> Option.defaultValue 0.f

                    Native.avatar_gpu_surface (
                        handle.Pointer,
                        i,
                        [| if material.DoubleSided then 1.f else 0.f
                           seeThrough
                           rawEdgeSize
                           edgeAlpha
                           edge
                           material.EdgeColor.X
                           material.EdgeColor.Y
                           material.EdgeColor.Z |]
                    )
                    |> check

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

                    for k = 0 to morph.Offsets.Length - 1 do
                        let vertex, _ = morph.Offsets[k]
                        morphCounts[vertex] <- morphCounts[vertex] + 1

                    for k = 0 to morph.UvOffsets.Length - 1 do
                        let vertex, _ = morph.UvOffsets[k]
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
                        Array.zeroCreate<uint32> (count * 4)

                let bits = BitConverter.SingleToUInt32Bits

                for m = 0 to model.Morphs.Length - 1 do
                    let offsets = model.Morphs[m].Offsets

                    for k = 0 to offsets.Length - 1 do
                        let vertex, delta = offsets[k]
                        let dst = morphCursors[vertex] * 4
                        morphCursors[vertex] <- morphCursors[vertex] + 1
                        morphs[dst] <- bits delta.X
                        morphs[dst + 1] <- bits delta.Y
                        morphs[dst + 2] <- bits delta.Z
                        morphs[dst + 3] <- uint32 m

                for m = 0 to model.Morphs.Length - 1 do
                    let uvOffsets = model.Morphs[m].UvOffsets

                    for k = 0 to uvOffsets.Length - 1 do
                        let vertex, uvDelta = uvOffsets[k]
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
                    let p = model.Vertices[i].Position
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

                let rest = Array.zeroCreate<uint32> (vCount * 32)

                let packVertexRange startIdx endIdx =
                    for i = startIdx to endIdx do
                        let v = model.Vertices[i]
                        let offset = i * 32
                        let kx, ky, kz = keyX[i], keyY[i], keyZ[i]
                        let mutable smoothSum = v.Normal
                        let mutable j = bucketHead[weldHash kx ky kz]
                        let mutable matched = 0

                        while j >= 0 && matched < 16 do
                            if keyX[j] = kx && keyY[j] = ky && keyZ[j] = kz then
                                matched <- matched + 1

                                if j <> i then
                                    let nj = model.Vertices[j].Normal

                                    if Vector3.Dot(v.Normal, nj) > -0.15f then
                                        smoothSum <- smoothSum + nj

                            j <- nextInBucket[j]

                        rest[offset] <- bits v.Position.X
                        rest[offset + 1] <- bits v.Position.Y
                        rest[offset + 2] <- bits v.Position.Z
                        rest[offset + 3] <- bits v.EdgeScale
                        rest[offset + 4] <- bits v.Normal.X
                        rest[offset + 5] <- bits v.Normal.Y
                        rest[offset + 6] <- bits v.Normal.Z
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

                Native.avatar_gpu_skinning_v2 (
                    handle.Pointer,
                    rest,
                    model.Vertices.Length,
                    morphs,
                    count,
                    model.Bones.Length,
                    model.Morphs.Length
                )
                |> check

                poseData[0] <- float32 model.Bones.Length

                Native.avatar_gpu_lighting_v2 (handle.Pointer, profile.Lighting) |> check
                Native.avatar_gpu_post (handle.Pointer, profile.Post) |> check

                for material in profile.Materials do
                    Native.avatar_gpu_pbr (handle.Pointer, material.Index, material.Surface)
                    |> check

                    Native.avatar_gpu_layers (handle.Pointer, material.Index, material.Layers)
                    |> check

                    Native.avatar_gpu_toon (handle.Pointer, material.Index, material.Toon) |> check

                    Native.avatar_gpu_anime (handle.Pointer, material.Index, material.Anime)
                    |> check

                    match material.Roughness with
                    | None -> ()
                    | Some map ->
                        Native.avatar_gpu_roughness (handle.Pointer, material.Index, map.Width, map.Height, map.Samples)
                        |> check

                    match material.Normal with
                    | None -> ()
                    | Some map ->
                        Native.avatar_gpu_normal_map (handle.Pointer, material.Index, map.Width, map.Height, map.Pixels)
                        |> check

                    match material.Sdf with
                    | None -> ()
                    | Some map ->
                        Native.avatar_gpu_sdf_map (handle.Pointer, material.Index, map.Width, map.Height, map.Samples)
                        |> check
            with _ ->
                handle.Dispose()
                reraise ()

        let description = nativeText (Native.avatar_gpu_description handle.Pointer)
        let anisotropy = Native.avatar_gpu_anisotropy handle.Pointer

        let updateMaterialMorphs (weights: float32 array) =
            if hasMaterialMorphs then
                let mutable anyActive = false

                for m in 0 .. weights.Length - 1 do
                    if weights[m] > 0.f && model.Morphs[m].MaterialOffsets.Length > 0 then
                        anyActive <- true

                if anyActive || materialMorphDirty then
                    for i in 0 .. materialFactors.Length - 1 do
                        let f = materialFactors[i]
                        f[0] <- 1.f
                        f[1] <- 1.f
                        f[2] <- 1.f
                        f[3] <- model.Materials[i].Diffuse.W
                        f[4] <- 0.f
                        f[5] <- 0.f
                        f[6] <- 0.f
                        f[7] <- 0.f
                        morphDiffMulA[i] <- 1.f
                        morphDiffAddA[i] <- 0.f
                        morphTexMulA[i] <- 1.f
                        morphTexAddA[i] <- 0.f

                    if anyActive then
                        for m in 0 .. weights.Length - 1 do
                            let w = weights[m]

                            if w > 0.f then
                                for mo in model.Morphs[m].MaterialOffsets do
                                    let lo = if mo.Material < 0 then 0 else mo.Material

                                    let hi =
                                        if mo.Material < 0 then
                                            materialFactors.Length - 1
                                        else
                                            mo.Material

                                    for idx in lo..hi do
                                        let f = materialFactors[idx]
                                        let r = mo.Diffuse.X * mo.TextureTint.X
                                        let g = mo.Diffuse.Y * mo.TextureTint.Y
                                        let b = mo.Diffuse.Z * mo.TextureTint.Z

                                        if mo.IsAdditive then
                                            f[4] <- f[4] + (mo.Diffuse.X + mo.TextureTint.X) * w
                                            f[5] <- f[5] + (mo.Diffuse.Y + mo.TextureTint.Y) * w
                                            f[6] <- f[6] + (mo.Diffuse.Z + mo.TextureTint.Z) * w
                                            morphDiffAddA[idx] <- morphDiffAddA[idx] + mo.Diffuse.W * w
                                            morphTexAddA[idx] <- morphTexAddA[idx] + mo.TextureTint.W * w
                                        else
                                            f[0] <- f[0] * (1.f + (r - 1.f) * w)
                                            f[1] <- f[1] * (1.f + (g - 1.f) * w)
                                            f[2] <- f[2] * (1.f + (b - 1.f) * w)
                                            morphDiffMulA[idx] <- morphDiffMulA[idx] * (1.f + (mo.Diffuse.W - 1.f) * w)

                                            morphTexMulA[idx] <-
                                                morphTexMulA[idx] * (1.f + (mo.TextureTint.W - 1.f) * w)

                        for i in 0 .. materialFactors.Length - 1 do
                            let effDiffA =
                                Math.Clamp(model.Materials[i].Diffuse.W * morphDiffMulA[i] + morphDiffAddA[i], 0.f, 1.f)

                            let f = materialFactors[i]
                            f[3] <- effDiffA * morphTexMulA[i]
                            f[7] <- effDiffA * morphTexAddA[i]

                    for i in 0 .. materialFactors.Length - 1 do
                        Native.avatar_gpu_material_morph (handle.Pointer, i, materialFactors[i])
                        |> check

                    materialMorphDirty <- anyActive

        let prepare (state: SceneState) (pose: Pose) width height pixelAspect =
            let matrices, weights = pose.Matrices, pose.MorphWeights

            if matrices.Length <> model.Bones.Length || weights.Length <> model.Morphs.Length then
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
            Native.avatar_gpu_pose (handle.Pointer, poseData, poseData.Length) |> check
            updateMaterialMorphs weights

            let target, distance =
                Camera.targetAndDistance face model.Height fullBounds state width height pixelAspect

            let floorPoint =
                (Camera.projection face model.Height fullBounds state width height pixelAspect) Vector3.Zero

            // Camera-adaptive shadow sphere scale maximizes facial shadow texel density in portraits.
            let shadowScale =
                match state.Composition with
                | Composition.Full -> 1.f
                | Composition.UpperBody -> Math.Clamp(0.50f / Math.Clamp(state.Zoom, 0.5f, 1.5f), 0.28f, 0.85f)
                | Composition.Close -> Math.Clamp(0.36f / Math.Clamp(state.Zoom, 0.5f, 1.5f), 0.22f, 0.75f)

            let headPos, headRadius, headFwd =
                if headBone >= 0 && headBone < matrices.Length then
                    let m = matrices[headBone]
                    let pos = Vector3.Transform(headLandmark, m)
                    let fwd = Vector3.TransformNormal(-Vector3.UnitZ, m)

                    let normFwd =
                        if fwd.LengthSquared() > 1e-8f then
                            Vector3.Normalize fwd
                        else
                            -Vector3.UnitZ

                    pos, max 0.01f (model.Height * 0.095f), normFwd
                else
                    headLandmark, 0.f, -Vector3.UnitZ

            [| target.X
               target.Y
               target.Z
               distance
               state.Yaw
               state.Pitch
               pixelAspect
               floorPoint.X
               floorPoint.Y
               state.Zoom
               model.Height * 100.f
               model.Height
               shadowScale
               headPos.X
               headPos.Y
               headPos.Z
               headRadius
               headFwd.X
               headFwd.Y
               headFwd.Z |]

        member _.Description = description
        member _.Anisotropy = anisotropy

        member _.Reset() =
            lock gate (fun () ->
                ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")
                Native.avatar_gpu_reset handle.Pointer)

        member _.SetGlyphMode(mode: AvatarGlyphMode) =
            lock gate (fun () ->
                ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")

                if mode <> currentGlyphMode then
                    currentGlyphMode <- mode

                    Native.avatar_gpu_glyph_mode (handle.Pointer, if mode = AvatarGlyphMode.Braille then 1 else 0)
                    |> check)

        member private _.Render(state: SceneState, pose: Pose, columns, rows, capture, token: CancellationToken) =
            lock gate (fun () ->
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
                let parameters = prepare state pose (columns * 8) (rows * 16) 1.f
                let frame = new CellFrame(columns, rows)

                try
                    if capture then
                        Native.avatar_gpu_submit_capture (handle.Pointer, columns, rows, parameters)
                        |> check
                    else
                        Native.avatar_gpu_submit_cells (handle.Pointer, 0n, columns, rows, parameters)
                        |> check

                    let samples =
                        if capture then
                            Array.zeroCreate<uint32> (columns * rows * 128 * 2)
                        else
                            Array.empty

                    GpuCompletion.wait
                        (fun () ->
                            let status = Native.avatar_gpu_wait_cells handle.Pointer

                            if status < 0 then
                                check 0

                            status = 1)
                        token
                        (TimeSpan.FromSeconds 10.)

                    let bytes = unativeint (columns * rows * 20)

                    if capture then
                        Native.avatar_gpu_collect_capture (
                            handle.Pointer,
                            frame.Buffer,
                            bytes,
                            samples,
                            unativeint (samples.Length * 4)
                        )
                        |> check
                    else
                        Native.avatar_gpu_collect_cells (handle.Pointer, frame.Buffer, bytes) |> check

                    GC.KeepAlive(handle)
                    frame, samples
                with _ ->
                    Native.avatar_gpu_cancel_cells handle.Pointer
                    (frame :> IDisposable).Dispose()
                    reraise ())

        member this.RenderFrame(state, pose, columns, rows, ?cancellationToken: CancellationToken) =
            this.Render(state, pose, columns, rows, false, defaultArg cancellationToken CancellationToken.None)
            |> fst

        /// Pooled capture and inline payload encoding for Kitty or Sixel graphics frames.
        /// Pixels arrive at `graphicsOutputSize`; cells still use the 8×16 fitting grid for hit-testing.
        member _.RenderGraphicsFrame
            (
                state: SceneState,
                pose: Pose,
                columns: int,
                rows: int,
                cellPixelWidth: int,
                cellPixelHeight: int,
                encodeUtf8: int -> int -> uint32 array -> struct (byte array * int),
                token: CancellationToken,
                ?graphicsFormat: GraphicsFormat
            ) =
            lock gate (fun () ->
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
                let parameters = prepare state pose (columns * 8) (rows * 16) 1.f
                let width, height = graphicsOutputSize columns rows cellPixelWidth cellPixelHeight
                let sampleLen = width * height * 2
                let rented = ArrayPool<uint32>.Shared.Rent sampleLen
                let mutable resultFrame: CellFrame option = None

                try
                    try
                        Native.avatar_gpu_submit_graphics (handle.Pointer, columns, rows, width, height, parameters)
                        |> check

                        GpuCompletion.wait
                            (fun () ->
                                let status = Native.avatar_gpu_wait_cells handle.Pointer

                                if status < 0 then
                                    check 0

                                status = 1)
                            token
                            (TimeSpan.FromSeconds 10.)

                        let bytes = unativeint (columns * rows * 20)
                        let tempCells = ArrayPool<uint32>.Shared.Rent(columns * rows * 5)

                        try
                            Native.avatar_gpu_collect_capture (
                                handle.Pointer,
                                tempCells,
                                bytes,
                                rented,
                                unativeint (sampleLen * 4)
                            )
                            |> check

                            GC.KeepAlive(handle)
                            let struct (utf8Buf, utf8Len) = encodeUtf8 width height rented

                            let frame =
                                new CellFrame(
                                    columns,
                                    rows,
                                    pooledPngBase64Utf8 = utf8Buf,
                                    pooledPngBase64Utf8Length = utf8Len,
                                    ?graphicsFormat = graphicsFormat
                                )

                            tempCells.AsSpan(0, columns * rows * 5).CopyTo(frame.Buffer)
                            resultFrame <- Some frame
                            frame
                        finally
                            ArrayPool<uint32>.Shared.Return tempCells
                    with _ ->
                        Native.avatar_gpu_cancel_cells handle.Pointer
                        resultFrame |> Option.iter (fun f -> (f :> IDisposable).Dispose())
                        reraise ()
                finally
                    ArrayPool<uint32>.Shared.Return rented)

        /// Pixel output skips glyph matching. The caller must dispose the returned frame.
        member _.RenderPixels(state, pose, width, height, ?cancellationToken: CancellationToken) =
            let token = defaultArg cancellationToken CancellationToken.None

            lock gate (fun () ->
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
                let parameters = prepare state pose width height 1.f
                let mutable frame: PixelFrame option = None

                try
                    Native.avatar_gpu_submit_pixels (handle.Pointer, width, height, parameters)
                    |> check

                    let owned = new PixelFrame(width, height)
                    frame <- Some owned

                    GpuCompletion.wait
                        (fun () ->
                            let status = Native.avatar_gpu_wait_cells handle.Pointer

                            if status < 0 then
                                check 0

                            status = 1)
                        token
                        (TimeSpan.FromSeconds 10.)

                    Native.avatar_gpu_collect_pixels (handle.Pointer, owned.Buffer, unativeint (width * height * 8))
                    |> check

                    GC.KeepAlive(handle)
                    owned
                with _ ->
                    Native.avatar_gpu_cancel_cells handle.Pointer
                    frame |> Option.iter (fun value -> (value :> IDisposable).Dispose())
                    reraise ())

        /// Explicit diagnostics only; ordinary rendering never reads back source samples.
        member this.CaptureFrame(state, pose, columns, rows, ?cancellationToken: CancellationToken) =
            let frame, samples =
                this.Render(state, pose, columns, rows, true, defaultArg cancellationToken CancellationToken.None)

            use owned = frame

            { Columns = columns
              Rows = rows
              Samples = samples
              Cells = owned.Words.ToArray() }

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        handle.Dispose())
