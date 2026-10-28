namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open System.Text
open System.Diagnostics
open System.Threading

/// A poll returns false while pending and raises on failure. No driver wait is requested.
module GpuCompletion =
    let wait (poll: unit -> bool) (token: CancellationToken) (timeout: TimeSpan) =
        if timeout <= TimeSpan.Zero then
            invalidArg "timeout" "Readback timeout must be positive."

        let timeoutTicks = timeout.Ticks
        let start = Stopwatch.GetTimestamp()
        let mutable ready = false

        while not ready do
            token.ThrowIfCancellationRequested()

            if Stopwatch.GetElapsedTime(start).Ticks >= timeoutTicks then
                raise (TimeoutException("GPU readback timed out."))

            ready <- poll ()

            if not ready then
                token.WaitHandle.WaitOne(1) |> ignore

/// Offscreen graphics and adaptive character matching through wgpu-native.
module GpuRaster =
    module private Native =
        [<Literal>]
        let Library = "galatea-avatar-gpu"

        [<DllImport(Library, CharSet = CharSet.Ansi)>]
        extern nativeint avatar_gpu_create_selected(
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
        extern int avatar_gpu_mesh(nativeint renderer, int vertices, int[] indices, int count)

        [<DllImport(Library)>]
        extern int avatar_gpu_skinning(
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
        extern int avatar_gpu_texture(nativeint renderer, int index, int width, int height, byte[] rgba)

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
        extern int avatar_gpu_lighting(nativeint renderer, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_pbr(nativeint renderer, int index, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_layers(nativeint renderer, int index, float32[] settings)

        [<DllImport(Library)>]
        extern int avatar_gpu_roughness(nativeint renderer, int index, int width, int height, byte[] values)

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
        extern int avatar_gpu_poll_cells(nativeint renderer)

        [<DllImport(Library)>]
        extern int avatar_gpu_collect_cells(nativeint renderer, [<Out>] uint32[] cells, unativeint bytes)

        [<DllImport(Library)>]
        extern void avatar_gpu_cancel_cells(nativeint renderer)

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
                Native.avatar_gpu_create_selected (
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
    type Renderer(model: Model, ?gpu: string, ?studio: bool, ?materialProfile: string) =
        do
            if model.Materials.Length < 1 || model.Materials.Length > Model.maximumMaterials then
                invalidArg "model" (sprintf "Avatar models require 1 to %d materials." Model.maximumMaterials)

            if studio = Some false && materialProfile.IsSome then
                invalidArg "materialProfile" "A studio material profile requires studio lighting."

        let gate = obj ()
        let profile = MaterialProfile.load model studio materialProfile
        let handle = create model (Option.defaultValue "" gpu)

        let poseData =
            Array.zeroCreate<float32> (4 + model.Bones.Length * 16 + model.Morphs.Length)

        let face = Camera.faceAnchor model
        let fullBounds = Camera.fullBounds model
        let mutable disposed = false

        let check result =
            if result = 0 then
                invalidOp ("GPU renderer: " + nativeText (Native.avatar_gpu_error handle.Pointer))

        do
            try
                Native.avatar_gpu_mesh (handle.Pointer, model.Vertices.Length, model.Indices, model.Indices.Length)
                |> check

                for i in 0 .. model.Textures.Length - 1 do
                    let texture = model.Textures[i]
                    let rgba = Array.zeroCreate<byte> (texture.Pixels.Length * 4)

                    for j in 0 .. texture.Pixels.Length - 1 do
                        let p = texture.Pixels[j]
                        rgba[j * 4] <- p.R
                        rgba[j * 4 + 1] <- p.G
                        rgba[j * 4 + 2] <- p.B
                        rgba[j * 4 + 3] <- p.A

                    Native.avatar_gpu_texture (handle.Pointer, i, texture.Width, texture.Height, rgba)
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

                    Native.avatar_gpu_surface (
                        handle.Pointer,
                        i,
                        [| if material.DoubleSided then 1.f else 0.f
                           0.f
                           0.f
                           0.f
                           edge
                           material.EdgeColor.X
                           material.EdgeColor.Y
                           material.EdgeColor.Z |]
                    )
                    |> check

                let perVertex =
                    Array.init model.Vertices.Length (fun _ -> ResizeArray<int * Vector3>())

                for m in 0 .. model.Morphs.Length - 1 do
                    for vertex, delta in model.Morphs[m].Offsets do
                        perVertex[vertex].Add(m, delta)

                let rest = Array.zeroCreate<uint32> (model.Vertices.Length * 20)
                let entries = ResizeArray<uint32>()
                let bits = BitConverter.SingleToUInt32Bits

                for i in 0 .. model.Vertices.Length - 1 do
                    let v = model.Vertices[i]
                    let offset = i * 20
                    rest[offset] <- bits v.Position.X
                    rest[offset + 1] <- bits v.Position.Y
                    rest[offset + 2] <- bits v.Position.Z
                    rest[offset + 4] <- bits v.Normal.X
                    rest[offset + 5] <- bits v.Normal.Y
                    rest[offset + 6] <- bits v.Normal.Z

                    if v.Bones.Length > 4 || v.Bones.Length <> v.Weights.Length then
                        invalidArg "model" "GPU skinning requires one to four bone influences per vertex."

                    for j in 0 .. v.Bones.Length - 1 do
                        rest[offset + 8 + j] <- uint32 v.Bones[j]
                        rest[offset + 12 + j] <- bits v.Weights[j]

                    rest[offset + 16] <- uint32 (entries.Count / 4)
                    rest[offset + 17] <- uint32 perVertex[i].Count
                    rest[offset + 18] <- bits v.UV.X
                    rest[offset + 19] <- bits v.UV.Y

                    for m, delta in perVertex[i] do
                        entries.Add(bits delta.X)
                        entries.Add(bits delta.Y)
                        entries.Add(bits delta.Z)
                        entries.Add(uint32 m)

                let count = entries.Count / 4

                let morphs =
                    if count = 0 then
                        Array.zeroCreate<uint32> 4
                    else
                        entries.ToArray()

                Native.avatar_gpu_skinning (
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

                match profile with
                | None -> ()
                | Some settings ->
                    Native.avatar_gpu_lighting (handle.Pointer, settings.Lighting) |> check

                    for material in settings.Materials do
                        Native.avatar_gpu_pbr (handle.Pointer, material.Index, material.Surface)
                        |> check

                        Native.avatar_gpu_layers (handle.Pointer, material.Index, material.Layers)
                        |> check

                        match material.Roughness with
                        | None -> ()
                        | Some map ->
                            Native.avatar_gpu_roughness (
                                handle.Pointer,
                                material.Index,
                                map.Width,
                                map.Height,
                                map.Samples
                            )
                            |> check
            with _ ->
                handle.Dispose()
                reraise ()

        let description = nativeText (Native.avatar_gpu_description handle.Pointer)
        let anisotropy = Native.avatar_gpu_anisotropy handle.Pointer

        let prepare (state: SceneState) (pose: Pose) width height pixelAspect =
            let matrices, weights = pose.Matrices, pose.MorphWeights

            if matrices.Length <> model.Bones.Length || weights.Length <> model.Morphs.Length then
                invalidArg "pose" "Pose dimensions do not match the uploaded model."

            MemoryMarshal.Cast<Matrix4x4, float32>(matrices.AsSpan()).CopyTo(poseData.AsSpan(4))
            weights.AsSpan().CopyTo(poseData.AsSpan(4 + matrices.Length * 16))
            Native.avatar_gpu_pose (handle.Pointer, poseData, poseData.Length) |> check

            let target, distance =
                Camera.targetAndDistance face model.Height fullBounds state width height pixelAspect

            let floorPoint =
                (Camera.projection face model.Height fullBounds state width height pixelAspect) Vector3.Zero

            let parameters =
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
                   float32 state.Light
                   model.Height * 100.f |]

            parameters

        member _.Description = description
        member _.Anisotropy = anisotropy

        member _.Reset() =
            lock gate (fun () ->
                ObjectDisposedException.ThrowIf(disposed, "GpuRaster.Renderer")
                Native.avatar_gpu_reset handle.Pointer)

        member _.RenderFrame(state: SceneState, pose: Pose, columns, rows, ?cancellationToken: CancellationToken) =
            let token = defaultArg cancellationToken CancellationToken.None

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
                    Native.avatar_gpu_submit_cells (handle.Pointer, 0n, columns, rows, parameters)
                    |> check

                    GpuCompletion.wait
                        (fun () ->
                            let status = Native.avatar_gpu_poll_cells handle.Pointer

                            if status < 0 then
                                check 0

                            status = 1)
                        token
                        (TimeSpan.FromSeconds 10.)

                    Native.avatar_gpu_collect_cells (handle.Pointer, frame.Buffer, unativeint (columns * rows * 20))
                    |> check

                    GC.KeepAlive(handle)
                    frame
                with _ ->
                    Native.avatar_gpu_cancel_cells handle.Pointer
                    (frame :> IDisposable).Dispose()
                    reraise ())

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        handle.Dispose())
