namespace Galatea.Terminal

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

/// Monotonic timestamps for one completed UI frame; output completion is not display presentation.
[<Struct>]
type UiFrameTiming =
    {
        StartedAt: int64
        ComposedAt: int64
        WrittenAt: int64
        OutputCharacters: int
    }

[<NoComparison>]
type internal PreparedTerminalFrame<'Layout> =
    {
        Frame: Frame
        Layout: 'Layout
        Generation: int64
        EffectiveCursorColor: Color
        BaselineVersion: int64
        Output: TerminalOutput
        StartedAt: int64
        ComposedAt: int64
    }

[<NoEquality; NoComparison>]
type private PresentationOutput<'Layout> =
    | Frame of PreparedTerminalFrame<'Layout>
    | Control
    | Clipboard of settle: (Result<unit, string> -> unit) * recover: (unit -> unit)

[<NoEquality; NoComparison>]
type private PresentationWrite<'Layout> =
    {
        Completion: Task<int64>
        Output: PresentationOutput<'Layout>
    }

/// UI-owned output state. Transport completion and displayed metadata stay paired.
type internal TerminalPresentation<'Layout>() =
    let mutable generation = 0L
    let mutable cursorColor = Default
    let mutable restoreCursor = false
    let mutable baselineVersion = 0L

    [<VolatileField>]
    let mutable displayed: (int64 * Frame * 'Layout) option = None

    let first = CellBuffer(0, 0)
    let second = CellBuffer(0, 0)
    let mutable writing: PresentationWrite<'Layout> option = None

    let requireIdle () =
        if writing.IsSome then
            invalidOp "Terminal presentation already has a write in flight."

    let cursorWritten color =
        cursorColor <- color
        restoreCursor <- color <> Default

    let commit frame writtenAt =
        cursorWritten frame.EffectiveCursorColor
        baselineVersion <- baselineVersion + 1L
        displayed <- Some(frame.Generation, frame.Frame, frame.Layout)

        {
            StartedAt = frame.StartedAt
            ComposedAt = frame.ComposedAt
            WrittenAt = writtenAt
            OutputCharacters = frame.Output.Length
        }

    let submit (writer: TerminalWriter) bytes output cancellation notify =
        requireIdle ()
        let pending = writer.WriteAsync(bytes, cancellation)

        writing <-
            Some
                {
                    Completion = pending
                    Output = output
                }

        pending.ContinueWith(
            (fun (_: Task<int64>) -> notify ()),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    let settleClipboard (completion: Task<int64>) settle =
        let result =
            try
                completion.GetAwaiter().GetResult() |> ignore
                Ok()
            // boundary: A partial clipboard write fails its receipt and requires stream recovery.
            with error ->
                Error error.Message

        settle result
        result

    member _.IsIdle = writing.IsNone
    member _.Displayed = displayed |> Option.map (fun (_, _, layout) -> layout)

    member _.SnapshotText() =
        displayed
        |> Option.map (fun (_, frame, _) -> CellSelection.Snapshot frame.Cells)

    member _.MatchesText(snapshot: CellSelection.Snapshot, anchor, endpoint) =
        displayed
        |> Option.exists (fun (_, frame, _) -> snapshot.Matches(frame.Cells, anchor, endpoint))

    member _.ManagedCursorColor = restoreCursor

    member _.CursorRestored() = cursorWritten Default

    member _.Reset() = generation <- generation + 1L

    member _.NextBuffer(width, height) =
        requireIdle ()

        let buffer =
            match displayed with
            | Some(_, frame, _) when obj.ReferenceEquals(frame.Cells, first) -> second
            | _ -> first

        buffer.Reset(width, height)
        buffer

    member _.Prepare(options, frame, layout, startedAt) =
        requireIdle ()

        let baseline, staleGraphics =
            match displayed with
            | Some(version, oldFrame, _) when version = generation -> ValueSome oldFrame, ValueNone
            | Some(_, oldFrame, _) -> ValueNone, oldFrame.Cells.Raster
            | None -> ValueNone, ValueNone

        let output = FrameOutput.renderFrom options baseline cursorColor staleGraphics frame

        {
            Frame = frame
            Layout = layout
            Generation = generation
            EffectiveCursorColor =
                match options.ColorDepth, frame.CursorColor with
                | Palette16, _
                | _, Indexed _ -> cursorColor
                | _, color -> color
            BaselineVersion = baselineVersion
            Output = output
            StartedAt = startedAt
            ComposedAt = Stopwatch.GetTimestamp()
        }

    member _.SubmitFrame(writer, frame, cancellation, notify) =
        requireIdle ()

        if frame.BaselineVersion <> baselineVersion then
            invalidOp "Prepared terminal frame has a stale diff baseline."

        if frame.Output.Length = 0 then
            Some(commit frame (Stopwatch.GetTimestamp()))
        else
            // A partial set may reach the terminal. A reset releases ownership only after its write succeeds.
            match frame.EffectiveCursorColor with
            | Rgb _ -> restoreCursor <- true
            | _ -> ()

            submit writer frame.Output (Frame frame) cancellation notify
            None

    member _.SubmitControl(writer, text, cancellation, notify) =
        submit writer (TerminalOutput.Text text) Control cancellation notify

    member this.SubmitClipboard(writer, text, cancellation, settle, notify, repaint) =
        let recover () =
            this.Reset()
            submit writer (TerminalOutput.Text "\u0018\u001b\\") Control cancellation notify
            repaint ()

        submit writer (TerminalOutput.Text text) (Clipboard(settle, recover)) cancellation notify

    member _.Poll() =
        match writing with
        | Some pending when pending.Completion.IsCompleted ->
            writing <- None

            match pending.Output with
            | Clipboard(settle, recover) ->
                if settleClipboard pending.Completion settle |> Result.isError then
                    recover ()

                None
            | Frame frame -> Some(commit frame (pending.Completion.GetAwaiter().GetResult()))
            | Control ->
                pending.Completion.GetAwaiter().GetResult() |> ignore
                None
        | _ -> None

    /// The owner cancels transport first. A failed or abandoned frame never commits.
    member _.JoinPendingAsync() =
        task {
            let pending = writing
            writing <- None

            match pending with
            | Some operation ->
                let! result =
                    task {
                        try
                            let! _ = operation.Completion
                            return Ok()
                        // boundary: Shutdown settles abandoned output before terminal mode restoration.
                        with error ->
                            return Error error.Message
                    }

                match operation.Output, result with
                | Clipboard(settle, _), _ -> settle result
                | Frame frame, Ok() -> cursorWritten frame.EffectiveCursorColor
                | _ -> ()
            | None -> ()
        }
