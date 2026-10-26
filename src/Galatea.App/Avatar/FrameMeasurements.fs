namespace Galatea.Avatar

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open Galatea.Terminal

/// Optional, bounded diagnostics. The UI thread owns selection and observation.
type FrameMeasurements(path: string) =
    let samples =
        Array.zeroCreate<struct (float * float * float * float * float * float * float)> 4096

    let mutable count = 0L
    let mutable selected = None
    let mutable lastSequence = 0L
    let mutable lastInput = 0L

    let milliseconds ticks =
        float ticks * 1000. / float Stopwatch.Frequency

    member _.Clear() = selected <- None

    member _.Select(frame: CompletedFrame) =
        selected <-
            Some(
                struct (frame.Sequence,
                        frame.Request.InputChangedAt,
                        frame.CapturedAt,
                        frame.CompletedAt,
                        Stopwatch.GetTimestamp(),
                        frame.CaptureMilliseconds,
                        frame.RenderMilliseconds)
            )

    member _.Observe(timing: UiFrameTiming) =
        match selected with
        | Some(struct (sequence, input, captured, completed, selectedAt, captureMs, renderMs)) when
            sequence <> lastSequence && timing.OutputCharacters > 0
            ->
            let inputAge =
                if input <> lastInput then
                    milliseconds (timing.WrittenAt - input)
                else
                    Double.NaN

            samples[int (count % int64 samples.Length)] <-
                struct (milliseconds (timing.WrittenAt - captured),
                        milliseconds (selectedAt - completed),
                        captureMs,
                        renderMs,
                        milliseconds (timing.ComposedAt - timing.StartedAt),
                        milliseconds (timing.WrittenAt - timing.ComposedAt),
                        inputAge)

            count <- count + 1L
            lastSequence <- sequence
            lastInput <- input
        | _ -> ()

    interface IDisposable with
        member _.Dispose() =
            let retained = samples[.. int (min count (int64 samples.Length)) - 1]

            let metric name select =
                let values =
                    retained |> Array.map select |> Array.filter Double.IsFinite |> Array.sort

                let percentile fraction =
                    if values.Length = 0 then
                        0.
                    else
                        values[min (values.Length - 1) (int (float values.Length * fraction))]

                {| name = name
                   samples = values.Length
                   medianMs = percentile 0.5
                   p95Ms = percentile 0.95
                   maximumMs = percentile 1.
                   meanMs = if values.Length = 0 then 0. else Array.average values |}

            let result =
                {| scope =
                    "New GPU frames selected for nonempty terminal output; timestamps end at write completion, not terminal display."
                   samplePolicy =
                    "Last 4096 observations; input age counts the first observed frame after each render-input publication, not physical input latency."
                   completedFrames = count
                   metrics =
                    [| metric "frameAgeAtWrite" (fun struct (a, _, _, _, _, _, _) -> a)
                       metric "completedSlotWait" (fun struct (_, a, _, _, _, _, _) -> a)
                       metric "snapshotCapture" (fun struct (_, _, a, _, _, _, _) -> a)
                       metric "renderReadback" (fun struct (_, _, _, a, _, _, _) -> a)
                       metric "uiComposition" (fun struct (_, _, _, _, a, _, _) -> a)
                       metric "terminalWrite" (fun struct (_, _, _, _, _, a, _) -> a)
                       metric "newInputSnapshotToWrite" (fun struct (_, _, _, _, _, _, a) -> a) |] |}

            File.WriteAllText(path, JsonSerializer.Serialize(result, JsonSerializerOptions(WriteIndented = true)))
