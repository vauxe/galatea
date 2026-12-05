namespace Galatea.Avatar

open System
open System.Numerics
open System.Threading
open Galatea.Terminal

/// Renderer errors propagate to the terminal lifecycle.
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

    type Renderer(model: Model, ?gpu: string, ?materialProfile: string, ?motionProfile: string, ?bounds: Vector3 array)
        =
        do
            let backend =
                Environment.GetEnvironmentVariable("GALATEA_GPU_BACKEND")
                |> Option.ofObj
                |> Option.defaultValue "auto"

            if not (List.contains backend [ "auto"; "vulkan"; "gl"; "dx12"; "metal" ]) then
                invalidArg "GALATEA_GPU_BACKEND" "Use auto, vulkan, gl, dx12, or metal."

        let animator = createAnimator model motionProfile
        let modelHeight = model.Height

        let gpu =
            new GpuRaster.Renderer(model, ?gpu = gpu, ?materialProfile = materialProfile, ?bounds = bounds)

        let mutable previous: SceneState option = None

        let isCameraJump (old: SceneState) (next: SceneState) =
            let yawDelta = abs (MathF.IEEERemainder(next.Yaw - old.Yaw, MathF.Tau))
            let pitchDelta = abs (next.Pitch - old.Pitch)

            let zoomRatio =
                max (next.Zoom / max 0.01f old.Zoom) (old.Zoom / max 0.01f next.Zoom)

            let panDelta = Vector3.Distance(next.Pan, old.Pan)

            yawDelta > 0.35f
            || pitchDelta > 0.35f
            || zoomRatio > 1.25f
            || panDelta > max 0.05f (modelHeight * 0.25f)

        let prepare state =
            match previous with
            | Some old when
                old.Composition <> state.Composition
                || old.Visual <> state.Visual
                || old.Time > state.Time
                || isCameraJump old state
                ->
                gpu.Reset()
            | _ -> ()

            previous <- Some state
            animator.Evaluate state

        member _.Description = gpu.Description
        member _.IsSoftware = gpu.IsSoftware
        member _.Anisotropy = gpu.Anisotropy

        member _.Reset() =
            gpu.ResetAnimation(fun () ->
                previous <- None
                animator.Reset())

        /// Transfers ownership to the caller, which must dispose the frame.
        member _.RenderFrame(state, columns, rows, ?cancellationToken: CancellationToken) =
            gpu.RenderFrame(state, (fun () -> prepare state), columns, rows, ?cancellationToken = cancellationToken)

        /// Captures source pixels and fitted cells from the same scene submission.
        member _.CaptureFrame(state, columns, rows, ?cancellationToken: CancellationToken) =
            gpu.CaptureFrame(state, (fun () -> prepare state), columns, rows, ?cancellationToken = cancellationToken)

        /// Passes packed samples to the encoder for the duration of the call. The returned frame owns
        /// the encoder's rented byte array and returns it to ArrayPool<byte>.Shared on disposal.
        member _.RenderGraphicsFrame
            (
                state,
                columns,
                rows,
                cellPixelWidth,
                cellPixelHeight,
                encodeUtf8,
                ?graphicsFormat: GraphicsFormat,
                ?maximumPixels: int,
                ?cancellationToken: CancellationToken
            ) =
            gpu.RenderGraphicsFrame(
                state,
                (fun () -> prepare state),
                columns,
                rows,
                cellPixelWidth,
                cellPixelHeight,
                encodeUtf8,
                defaultArg cancellationToken CancellationToken.None,
                ?maximumPixels = maximumPixels,
                ?graphicsFormat = graphicsFormat
            )

        /// Transfers ownership of a pixel frame without running glyph matching.
        member _.RenderPixels(state, width, height, ?cancellationToken: CancellationToken) =
            gpu.RenderPixels(state, (fun () -> prepare state), width, height, ?cancellationToken = cancellationToken)

        interface IDisposable with
            member _.Dispose() = (gpu :> IDisposable).Dispose()
