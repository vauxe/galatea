namespace Galatea.Avatar

open Galatea.App.Common
open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Text.Json
open Galatea.Terminal

[<Struct>]
type private FrameSample =
    {
        FrameAge: float
        SlotWait: float
        Capture: float
        Render: float
        Composition: float
        Write: float
        InputAge: float
        Interval: float
    }

/// Optional, bounded diagnostics. The UI thread owns selection and observation.
type FrameMeasurements(path: string) =
    let samples = Array.zeroCreate<FrameSample> 4096
    let mutable disposed = 0
    let mutable count = 0L
    let mutable selected = None
    let mutable lastSequence = 0L
    let mutable lastInput = 0L
    let mutable firstWrittenAt = 0L
    let mutable lastWrittenAt = 0L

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

            let slot = int (count % int64 samples.Length)

            if count = 0L then
                firstWrittenAt <- timing.WrittenAt

            samples[slot] <-
                {
                    FrameAge = milliseconds (timing.WrittenAt - captured)
                    SlotWait = milliseconds (selectedAt - completed)
                    Capture = captureMs
                    Render = renderMs
                    Composition = milliseconds (timing.ComposedAt - timing.StartedAt)
                    Write = milliseconds (timing.WrittenAt - timing.ComposedAt)
                    InputAge = inputAge
                    Interval =
                        if count = 0L then
                            Double.NaN
                        else
                            milliseconds (timing.WrittenAt - lastWrittenAt)
                }

            count <- count + 1L
            lastSequence <- sequence
            lastInput <- input
            lastWrittenAt <- timing.WrittenAt
        | _ -> ()

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                let retained = samples[.. int (min count (int64 samples.Length)) - 1]

                let metric (name: string) select (w: Utf8JsonWriter) =
                    let values =
                        retained |> Array.map select |> Array.filter Double.IsFinite |> Array.sort

                    let percentile fraction =
                        if values.Length = 0 then
                            0.
                        else
                            values[min (values.Length - 1) (int (float values.Length * fraction))]

                    w.WriteStartObject()
                    w.WriteNumber("maximumMs", percentile 1.)
                    w.WriteNumber("meanMs", if values.Length = 0 then 0. else Array.average values)
                    w.WriteNumber("medianMs", percentile 0.5)
                    w.WriteString("name", name)
                    w.WriteNumber("p95Ms", percentile 0.95)
                    w.WriteNumber("p99Ms", percentile 0.99)
                    w.WriteNumber("samples", values.Length)
                    w.WriteEndObject()

                let observationSeconds = milliseconds (lastWrittenAt - firstWrittenAt) / 1000.

                let json =
                    JsonCodec.writeString JsonCodec.indented (fun w ->
                        w.WriteStartObject()
                        w.WriteNumber("completedFrames", count)
                        w.WriteStartArray "metrics"
                        metric "frameAgeAtWrite" _.FrameAge w
                        metric "completedSlotWait" _.SlotWait w
                        metric "snapshotCapture" _.Capture w
                        metric "renderReadback" _.Render w
                        metric "uiComposition" _.Composition w
                        metric "terminalWrite" _.Write w
                        metric "newInputSnapshotToWrite" _.InputAge w
                        metric "writtenFrameInterval" _.Interval w
                        w.WriteEndArray()
                        w.WriteNumber("observationSeconds", observationSeconds)

                        w.WriteString(
                            "samplePolicy",
                            "Last 4096 observations; input age counts the first observed frame after each render-input publication, not physical input latency."
                        )

                        w.WriteString(
                            "scope",
                            "New GPU frames selected for nonempty terminal output; timestamps end at write completion, not terminal display."
                        )

                        w.WriteNumber(
                            "writtenFramesPerSecond",
                            if observationSeconds > 0. then
                                float (count - 1L) / observationSeconds
                            else
                                0.
                        )

                        w.WriteEndObject())

                try
                    File.WriteAllText(path, json)
                with
                | :? ArgumentException
                | :? IOException
                | :? NotSupportedException
                | :? UnauthorizedAccessException
                | :? Security.SecurityException -> ()
