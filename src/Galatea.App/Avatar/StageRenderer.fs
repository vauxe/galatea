namespace Galatea.Avatar

open System
open System.Numerics
open System.Threading
open Galatea.Terminal

/// Adaptive rendering requires a hardware GPU. Errors propagate to the terminal lifecycle.
module StageRenderer =
    let internal createAnimator model (motionProfile: string option) =
        let vmd, motion =
            match motionProfile with
            | Some path when path.EndsWith(".vmd", StringComparison.OrdinalIgnoreCase) ->
                let clip = Vmd.load model path
                Some clip, Some(SecondaryMotion.fromModel model)
            | Some path -> None, Some(SecondaryMotion.load model path)
            | None -> None, None

        let springs = motion |> Option.filter (fun profile -> profile.Springs.Length > 0)
        Animator.Evaluator(model, ?motion = springs, ?vmd = vmd)

    type Renderer
        (
            model: Model,
            ?gpu: string,
            ?materialProfile: string,
            ?motionProfile: string,
            ?fontPath: string,
            ?glyphMode: AvatarGlyphMode,
            ?bounds: Vector3 array
        ) =
        do
            match Environment.GetEnvironmentVariable("GALATEA_RENDERER") with
            | null
            | "gpu" -> ()
            | _ ->
                invalidArg
                    "GALATEA_RENDERER"
                    "CPU fallback and renderer modes were removed. Unset GALATEA_RENDERER; a hardware GPU is required."

            let backend =
                Environment.GetEnvironmentVariable("GALATEA_GPU_BACKEND")
                |> Option.ofObj
                |> Option.defaultValue "auto"

            if not (List.contains backend [ "auto"; "vulkan"; "gl"; "dx12"; "metal" ]) then
                invalidArg "GALATEA_GPU_BACKEND" "Use auto, vulkan, gl, dx12, or metal."

        let animator = createAnimator model motionProfile

        let gpu =
            new GpuRaster.Renderer(
                model,
                ?gpu = gpu,
                ?materialProfile = materialProfile,
                ?fontPath = fontPath,
                ?glyphMode = glyphMode,
                ?bounds = bounds
            )

        let gate = obj ()
        let mutable previous: SceneState option = None
        let mutable disposed = false

        let check () =
            ObjectDisposedException.ThrowIf(disposed, "StageRenderer.Renderer")

        let isCameraJump (old: SceneState) (next: SceneState) =
            let yawDelta = abs (MathF.IEEERemainder(next.Yaw - old.Yaw, MathF.Tau))
            let pitchDelta = abs (next.Pitch - old.Pitch)

            let zoomRatio =
                max (next.Zoom / max 0.01f old.Zoom) (old.Zoom / max 0.01f next.Zoom)

            let panDelta = Vector3.Distance(next.Pan, old.Pan)

            yawDelta > 0.35f
            || pitchDelta > 0.35f
            || zoomRatio > 1.25f
            || panDelta > max 0.05f (model.Height * 0.25f)

        let prepare state =
            check ()

            match previous with
            | Some old when
                old.Composition <> state.Composition
                || old.Mode <> state.Mode
                || old.Time > state.Time
                || isCameraJump old state
                ->
                gpu.Reset()
            | _ -> ()

            previous <- Some state
            animator.Evaluate state

        member _.Description = gpu.Description
        member _.Anisotropy = gpu.Anisotropy

        member _.Reset() =
            lock gate (fun () ->
                check ()
                previous <- None
                animator.Reset()
                gpu.Reset())

        member _.SetGlyphMode(mode: AvatarGlyphMode) =
            lock gate (fun () ->
                check ()
                gpu.SetGlyphMode mode)

        /// Transfers ownership to the caller, which must dispose the frame.
        member _.RenderFrame(state, columns, rows, ?cancellationToken: CancellationToken) =
            lock gate (fun () ->
                check ()
                let token = defaultArg cancellationToken CancellationToken.None
                token.ThrowIfCancellationRequested()
                gpu.RenderFrame(state, prepare state, columns, rows, token))

        /// Captures source pixels and fitted cells from the same scene submission.
        member _.CaptureFrame(state, columns, rows, ?cancellationToken: CancellationToken) =
            lock gate (fun () ->
                check ()
                let token = defaultArg cancellationToken CancellationToken.None
                token.ThrowIfCancellationRequested()
                gpu.CaptureFrame(state, prepare state, columns, rows, token))

        member internal _.RenderGraphicsFrame
            (
                state,
                columns,
                rows,
                cellPixelWidth,
                cellPixelHeight,
                encodeUtf8,
                ?graphicsFormat: GraphicsFormat,
                ?cancellationToken: CancellationToken
            ) =
            lock gate (fun () ->
                check ()
                let token = defaultArg cancellationToken CancellationToken.None
                token.ThrowIfCancellationRequested()

                gpu.RenderGraphicsFrame(
                    state,
                    prepare state,
                    columns,
                    rows,
                    cellPixelWidth,
                    cellPixelHeight,
                    encodeUtf8,
                    token,
                    ?graphicsFormat = graphicsFormat
                ))

        /// Transfers ownership of a pixel frame without running glyph matching.
        member _.RenderPixels(state, width, height, ?cancellationToken: CancellationToken) =
            lock gate (fun () ->
                check ()
                let token = defaultArg cancellationToken CancellationToken.None
                token.ThrowIfCancellationRequested()
                gpu.RenderPixels(state, prepare state, width, height, token))

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        (gpu :> IDisposable).Dispose())
