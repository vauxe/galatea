namespace Galatea.Avatar

open System
open System.Threading

/// Adaptive rendering requires a hardware GPU. Errors propagate to the terminal lifecycle.
module StageRenderer =
    type Renderer(model: Model, ?gpu: string, ?studio: bool, ?materialProfile: string) =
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

        let animator = Animator.Evaluator(model)

        let gpu =
            new GpuRaster.Renderer(model, ?gpu = gpu, ?studio = studio, ?materialProfile = materialProfile)

        let gate = obj ()
        let mutable previous: SceneState option = None
        let mutable disposed = false

        let check () =
            ObjectDisposedException.ThrowIf(disposed, "StageRenderer.Renderer")

        let validateSize columns rows =
            if
                columns < 1
                || rows < 1
                || columns > 1024
                || rows > 1024
                || int64 columns * int64 rows > 262144L
            then
                invalidArg "columns" "Invalid terminal grid size."

        let prepare state =
            check ()

            match previous with
            | Some old when
                old.Composition <> state.Composition
                || old.Light <> state.Light
                || old.Action <> state.Action
                || old.ActionStart <> state.ActionStart
                || old.Expression <> state.Expression
                || old.Yaw <> state.Yaw
                || old.Pitch <> state.Pitch
                || old.Zoom <> state.Zoom
                || old.Pan <> state.Pan
                || old.Time > state.Time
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
                gpu.Reset())

        /// Transfers ownership to the caller, which must dispose the frame.
        member _.RenderFrame(state, columns, rows, ?cancellationToken: CancellationToken) =
            lock gate (fun () ->
                check ()
                validateSize columns rows
                let token = defaultArg cancellationToken CancellationToken.None
                token.ThrowIfCancellationRequested()
                gpu.RenderFrame(state, prepare state, columns, rows, token))

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        (gpu :> IDisposable).Dispose())
