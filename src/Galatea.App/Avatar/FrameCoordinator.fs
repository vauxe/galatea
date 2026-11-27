namespace Galatea.Avatar

open System
open System.Diagnostics
open System.Numerics
open System.Threading
open System.Threading.Tasks
open Galatea.Terminal

/// Immutable clock anchor; a worker derives time without reading mutable UI state.
type AnimationTime =
    { Anchor: int64
      Seconds: float
      Paused: bool }

    member this.At(timestamp: int64) =
        this.Seconds
        + (if this.Paused then
               0.
           else
               float (timestamp - this.Anchor) / float Stopwatch.Frequency)

/// Owned by the UI thread. Pause/resume publishes a replacement anchor.
type AnimationClock() =
    let mutable current =
        { Anchor = Stopwatch.GetTimestamp()
          Seconds = 0.
          Paused = false }

    member _.Snapshot = current
    member _.Time = current.At(Stopwatch.GetTimestamp())

    member _.Paused
        with get () = current.Paused
        and set value =
            if value <> current.Paused then
                let now = Stopwatch.GetTimestamp()

                current <-
                    { Anchor = now
                      Seconds = current.At now
                      Paused = value }

[<Struct>]
type FrameRequest =
    { State: SceneState
      Columns: int
      Rows: int
      CellPixelWidth: int
      CellPixelHeight: int
      Scrims: GraphicsScrim list
      Animating: bool
      InputChangedAt: int64 }

/// One UI writer; render workers acquire the entire immutable input atomically.
type RenderInput =
    { State: SceneState
      Clock: AnimationTime
      SleepAt: float
      ClickGaze: Vector2 option
      Columns: int
      Rows: int
      CellPixelWidth: int
      CellPixelHeight: int
      Scrims: GraphicsScrim list
      ChangedAt: int64 }

type RenderInputs(state: SceneState, clock: AnimationTime, columns, rows, ?cellPixelWidth: int, ?cellPixelHeight: int) =
    let mutable current =
        { State = { state with Time = 0. }
          Clock = clock
          SleepAt = Double.PositiveInfinity
          ClickGaze = None
          Columns = columns
          Rows = rows
          CellPixelWidth = defaultArg cellPixelWidth 8
          CellPixelHeight = defaultArg cellPixelHeight 16
          Scrims = []
          ChangedAt = Stopwatch.GetTimestamp() }

    member _.Publish
        (
            state: SceneState,
            clock,
            columns,
            rows,
            ?cellPixelWidth: int,
            ?cellPixelHeight: int,
            ?sleepAt: float,
            ?clickGaze: Vector2,
            ?scrims: GraphicsScrim list
        ) =
        let state = { state with Time = 0. }
        let sleepAt = defaultArg sleepAt Double.PositiveInfinity
        let cw = defaultArg cellPixelWidth 8
        let ch = defaultArg cellPixelHeight 16
        let scrims = defaultArg scrims []
        let old = Volatile.Read(&current)

        if
            old.State = state
            && old.Clock = clock
            && old.SleepAt = sleepAt
            && old.ClickGaze = clickGaze
            && old.Columns = columns
            && old.Rows = rows
            && old.CellPixelWidth = cw
            && old.CellPixelHeight = ch
            && old.Scrims = scrims
        then
            false
        else
            Volatile.Write(
                &current,
                { State = state
                  Clock = clock
                  SleepAt = sleepAt
                  ClickGaze = clickGaze
                  Columns = columns
                  Rows = rows
                  CellPixelWidth = cw
                  CellPixelHeight = ch
                  Scrims = scrims
                  ChangedAt = Stopwatch.GetTimestamp() }
            )

            true

    member _.Capture() =
        let input = Volatile.Read(&current)
        let time = input.Clock.At(Stopwatch.GetTimestamp())
        let state = AvatarPresence.atTime time input.SleepAt input.State

        { State =
            if state.Action <> Action.Idle && time >= SceneState.actionEndsAt state then
                { state with Action = Action.Idle }
            else
                match input.ClickGaze with
                | Some gaze ->
                    let weight = 0.35f * SceneState.actionWeight state

                    { state with
                        Gaze = Vector2.Lerp(state.Gaze, gaze, weight) }
                | None -> state
          Columns = input.Columns
          Rows = input.Rows
          CellPixelWidth = input.CellPixelWidth
          CellPixelHeight = input.CellPixelHeight
          Scrims = input.Scrims
          Animating = not input.Clock.Paused
          InputChangedAt = input.ChangedAt }

type CompletedFrame =
    { Request: FrameRequest
      Cells: CellFrame
      RenderMilliseconds: float
      Sequence: int64
      CapturedAt: int64
      CompletedAt: int64
      CaptureMilliseconds: float }

    interface IDisposable with
        member this.Dispose() = (this.Cells :> IDisposable).Dispose()

/// A single owning slot. Replacing or closing it disposes unconsumed values.
/// Publish returns true only when a consumer notification is required.
type LatestFrame<'T when 'T :> IDisposable>() =
    let gate = obj ()
    let mutable current: 'T option = None
    let mutable closed = false

    member _.Publish(value: 'T) =
        lock gate (fun () ->
            if closed then
                value.Dispose()
                false
            else
                let notify = current.IsNone
                current |> Option.iter (fun old -> old.Dispose())
                current <- Some value
                notify)

    member _.Take() =
        lock gate (fun () ->
            let value = current
            current <- None
            value)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                closed <- true
                current |> Option.iter (fun old -> old.Dispose())
                current <- None)

module FrameAcceptance =
    /// Viewport, playback mode, and discrete intent must match. All continuous
    /// camera inputs (including pan), gaze, and fatigue may lead the displayed frame.
    let accepts (current: FrameRequest) (completed: FrameRequest) =
        let a, b = current.State, completed.State

        current.Columns = completed.Columns
        && current.Rows = completed.Rows
        && current.CellPixelWidth = completed.CellPixelWidth
        && current.CellPixelHeight = completed.CellPixelHeight
        && current.Scrims = completed.Scrims
        && current.Animating = completed.Animating
        && (current.Animating || a.Time = b.Time)
        && a.Composition = b.Composition
        && a.Action = b.Action
        && a.ActionStart = b.ActionStart
        && a.Presence = b.Presence
        && a.PresenceStart = b.PresenceStart
        && a.PresenceFrom = b.PresenceFrom
        && a.Expression = b.Expression
        && a.SpeakingUntil = b.SpeakingUntil
        && a.Mode = b.Mode

/// Runs independently from terminal output. The capture callback reads an immutable input snapshot.
/// Zero target FPS means uncapped. Only one GPU call and one completed frame can be retained.
type FrameCoordinator
    (
        capture: unit -> FrameRequest,
        render: FrameRequest -> CancellationToken -> Task<CellFrame>,
        notify: unit -> unit,
        failed: unit -> unit,
        targetFps: float
    ) =
    do
        if
            not (Double.IsFinite targetFps)
            || targetFps < 0.
            || (targetFps > 0. && targetFps < 1.)
        then
            invalidArg "targetFps" "Frame rate must be zero or at least one FPS; zero means uncapped."

    let ready = new LatestFrame<CompletedFrame>()
    let changed = new SemaphoreSlim(0, 1)
    let wakeGate = obj ()
    let cancellation = new CancellationTokenSource()
    let token = cancellation.Token
    let mutable worker: Task = Task.CompletedTask
    let mutable failure: exn option = None
    let mutable started = false
    let mutable disposed = false

    let run () =
        task {
            try
                let mutable previous = None
                let mutable sequence = 0L

                while not token.IsCancellationRequested do
                    // Capture after pacing, immediately before evaluating animation.
                    let capturedAt = Stopwatch.GetTimestamp()
                    let request = capture ()
                    let captureMs = Stopwatch.GetElapsedTime(capturedAt).TotalMilliseconds

                    if
                        request.Columns < 20
                        || request.Rows < 6
                        || (not request.Animating && previous = Some request)
                    then
                        do! changed.WaitAsync(token)
                    else
                        let startedAt = Stopwatch.GetTimestamp()
                        let! cells = render request token
                        let elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                        sequence <- sequence + 1L

                        let frame =
                            { Request = request
                              Cells = cells
                              RenderMilliseconds = elapsed
                              Sequence = sequence
                              CapturedAt = capturedAt
                              CompletedAt = Stopwatch.GetTimestamp()
                              CaptureMilliseconds = captureMs }

                        if token.IsCancellationRequested then
                            (frame :> IDisposable).Dispose()
                        elif ready.Publish frame then
                            notify ()

                        previous <- Some request

                        if targetFps > 0. then
                            let modeCap =
                                match request.State.Mode with
                                | AvatarRenderMode.Sixel -> min targetFps 24.
                                | AvatarRenderMode.Graphics -> min targetFps 30.
                                | _ -> targetFps

                            let remaining =
                                1000. / modeCap - Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds

                            if remaining > 0. then
                                do! Task.Delay(TimeSpan.FromMilliseconds remaining, token)
            with
            | :? OperationCanceledException when token.IsCancellationRequested -> ()
            // boundary: Stop frame production and publish the render fault to the client.
            | error ->
                Volatile.Write(&failure, Some error)
                failed ()
        }

    member _.Wake() =
        lock wakeGate (fun () ->
            if not disposed && changed.CurrentCount = 0 then
                changed.Release() |> ignore)

    member _.Take() = ready.Take()
    member _.Failure = Volatile.Read(&failure)

    member _.Start() =
        lock wakeGate (fun () ->
            ObjectDisposedException.ThrowIf(disposed, "FrameCoordinator")

            if started then
                invalidOp "Frame coordinator is already started."

            worker <- Task.Run(Func<Task>(fun () -> run () :> Task))
            started <- true)

    interface IDisposable with
        member _.Dispose() =
            let release =
                lock wakeGate (fun () ->
                    if disposed then
                        false
                    else
                        disposed <- true
                        true)

            if release then
                cancellation.Cancel()

                try
                    worker.GetAwaiter().GetResult()
                finally
                    (ready :> IDisposable).Dispose()
                    changed.Dispose()
                    cancellation.Dispose()
