namespace Galatea.Avatar

open System
open System.Diagnostics
open System.Numerics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea.Terminal

/// Immutable clock anchor; a worker derives time without reading mutable UI state.
type AnimationTime =
    {
        Anchor: int64
        Seconds: float
        Paused: bool
    }

    member this.At(timestamp: int64) =
        this.Seconds
        + (if this.Paused then
               0.
           else
               float (timestamp - this.Anchor) / float Stopwatch.Frequency)

/// Owned by the UI thread. Pause/resume publishes a replacement anchor.
type AnimationClock(?getTimestamp: unit -> int64) =
    let getTimestamp = defaultArg getTimestamp Stopwatch.GetTimestamp

    let mutable current =
        {
            Anchor = getTimestamp ()
            Seconds = 0.
            Paused = false
        }

    member _.Snapshot = current
    member _.Time = current.At(getTimestamp ())

    member _.Paused
        with get () = current.Paused
        and set value =
            if value <> current.Paused then
                let now = getTimestamp ()

                current <-
                    {
                        Anchor = now
                        Seconds = current.At now
                        Paused = value
                    }

[<Struct>]
[<NoComparison>]
type FrameRequest =
    {
        State: SceneState
        Columns: int
        Rows: int
        CellPixelWidth: int
        CellPixelHeight: int
        Scrims: GraphicsScrim list
        Animating: bool
        MotionActive: bool
        InputChangedAt: int64
    }

    member this.HasViewport = this.Columns >= 20 && this.Rows >= 6
    member this.IsSettledSleep = AvatarPresence.isSettledSleep this.State

module internal FrameRequest =
    let viewport (request: FrameRequest) =
        struct (request.Columns, request.Rows, request.CellPixelWidth, request.CellPixelHeight, request.State.Mode)

    let sameRender (current: FrameRequest) (previous: FrameRequest) =
        { current with
            InputChangedAt = previous.InputChangedAt
            MotionActive = previous.MotionActive
        }
            =
            previous

/// One UI writer; render workers acquire the entire immutable input atomically.
[<NoComparison>]
type RenderInput =
    {
        State: SceneState
        Clock: AnimationTime
        SleepAt: float
        ClickGaze: Vector2 option
        Columns: int
        Rows: int
        CellPixelWidth: int
        CellPixelHeight: int
        Scrims: GraphicsScrim list
        AgentActive: bool
        MotionUntil: float
        ChangedAt: int64
    }

type RenderInputs
    (
        state: SceneState,
        clock: AnimationTime,
        columns,
        rows,
        ?cellPixelWidth: int,
        ?cellPixelHeight: int,
        ?getTimestamp: unit -> int64
    ) =
    let getTimestamp = defaultArg getTimestamp Stopwatch.GetTimestamp

    let mutable current =
        {
            State = { state with Time = 0. }
            Clock = clock
            SleepAt = Double.PositiveInfinity
            ClickGaze = None
            Columns = columns
            Rows = rows
            CellPixelWidth = defaultArg cellPixelWidth 8
            CellPixelHeight = defaultArg cellPixelHeight 16
            Scrims = []
            AgentActive = false
            MotionUntil = Double.NegativeInfinity
            ChangedAt = getTimestamp ()
        }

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
            ?scrims: GraphicsScrim list,
            ?agentActive: bool
        ) =
        let state = { state with Time = 0. }
        let sleepAt = defaultArg sleepAt Double.PositiveInfinity
        let cw = defaultArg cellPixelWidth 8
        let ch = defaultArg cellPixelHeight 16
        let scrims = defaultArg scrims []
        let agentActive = defaultArg agentActive false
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
            && old.AgentActive = agentActive
        then
            false
        else
            let changedAt = max (getTimestamp ()) (old.ChangedAt + 1L)

            let motionChanged =
                old.State.Yaw <> state.Yaw
                || old.State.Pitch <> state.Pitch
                || old.State.Zoom <> state.Zoom
                || old.State.Pan <> state.Pan
                || old.State.Composition <> state.Composition
                || old.State.Expression <> state.Expression
                || old.State.Gaze <> state.Gaze
                || old.State.Fatigue <> state.Fatigue
                || old.State.SpeakingUntil <> state.SpeakingUntil
                || old.ClickGaze <> clickGaze
                || old.AgentActive <> agentActive

            Volatile.Write(
                &current,
                {
                    State = state
                    Clock = clock
                    SleepAt = sleepAt
                    ClickGaze = clickGaze
                    Columns = columns
                    Rows = rows
                    CellPixelWidth = cw
                    CellPixelHeight = ch
                    Scrims = scrims
                    AgentActive = agentActive
                    MotionUntil =
                        if motionChanged then
                            let pose = AvatarPresence.atTime (clock.At(getTimestamp ())) sleepAt state
                            pose.Time + 1.
                        else
                            old.MotionUntil
                    ChangedAt = changedAt
                }
            )

            true

    member _.Capture() =
        let input = Volatile.Read(&current)

        let state =
            AvatarPresence.atTime (input.Clock.At(getTimestamp ())) input.SleepAt input.State

        let time = state.Time

        let state =
            if
                state.Action <> Action.Idle
                && (state.Presence = AvatarPresence.Sleeping
                    || time >= SceneState.actionEndsAt state)
            then
                { state with Action = Action.Idle }
            else
                match input.ClickGaze with
                | Some gaze ->
                    let weight = 0.35f * SceneState.actionWeight state

                    { state with
                        Gaze = Vector2.Lerp(state.Gaze, gaze, weight)
                    }
                | None -> state

        let motionActive =
            match state.Presence with
            | AvatarPresence.Sleeping -> not (AvatarPresence.isSettledSleep state)
            | AvatarPresence.Awake ->
                input.AgentActive
                || time < input.MotionUntil
                || state.Action <> Action.Idle
                || time < state.SpeakingUntil
                || (state.PresenceFrom > 0.f
                    && time - state.PresenceStart < AvatarPresence.wakeSettlesAfter)

        {
            State = state
            Columns = input.Columns
            Rows = input.Rows
            CellPixelWidth = input.CellPixelWidth
            CellPixelHeight = input.CellPixelHeight
            Scrims = input.Scrims
            Animating = not input.Clock.Paused
            MotionActive = motionActive
            InputChangedAt = input.ChangedAt
        }

[<NoComparison>]
type CompletedFrame =
    {
        Request: FrameRequest
        Viewport: RenderedViewport
        RenderMilliseconds: float
        Sequence: int64
        CapturedAt: int64
        CompletedAt: int64
        CaptureMilliseconds: float
    }

    interface IDisposable with
        member this.Dispose() =
            (this.Viewport :> IDisposable).Dispose()

/// A single owning slot. Replacing or closing it disposes unconsumed values.
/// Publish returns true only when a consumer notification is required.
type LatestFrame<'T when 'T :> IDisposable>() =
    let gate = Lock()
    let mutable current: 'T option = None
    let mutable closed = false

    member _.Publish(value: 'T) =
        let struct (retired, notify) =
            Galatea.Sync.withLock gate (fun () ->
                if closed then
                    struct (Some value, false)
                else
                    let old = current
                    current <- Some value
                    struct (old, old.IsNone))

        retired |> Option.iter _.Dispose()
        notify

    member _.Take() =
        Galatea.Sync.withLock gate (fun () ->
            let value = current
            current <- None
            value)

    interface IDisposable with
        member _.Dispose() =
            let retired =
                Galatea.Sync.withLock gate (fun () ->
                    closed <- true
                    let old = current
                    current <- None
                    old)

            retired |> Option.iter _.Dispose()

module FrameAcceptance =
    /// Viewport, playback mode, and discrete intent must match. All continuous
    /// camera inputs (including pan), gaze, and fatigue may lead the displayed frame.
    let accepts (current: FrameRequest) (completed: FrameRequest) =
        let a, b = current.State, completed.State

        FrameRequest.viewport current = FrameRequest.viewport completed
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
        && a.Visual = b.Visual

module internal FramePacing =
    let target mode isSoftware motionActive targetFps =
        let modeCap =
            match mode with
            | AvatarRenderMode.Sixel -> 24.
            | AvatarRenderMode.Graphics -> 30.
            | AvatarRenderMode.Cell _ when isSoftware -> 24.
            | AvatarRenderMode.Cell _ -> 60.

        min targetFps (if motionActive then modeCap else 15.)

/// Runs independently from terminal output. The capture callback reads an immutable input snapshot.
/// Zero target FPS means uncapped. Only one GPU call and one completed frame can be retained.
type FrameCoordinator
    (
        capture: unit -> FrameRequest,
        render: FrameRequest -> CancellationToken -> Task<RenderedViewport>,
        notify: unit -> unit,
        failed: unit -> unit,
        targetFps: float,
        ?isSoftware: unit -> bool
    ) =
    do
        if
            not (Double.IsFinite targetFps)
            || targetFps < 0.
            || (targetFps > 0. && targetFps < 1.)
        then
            invalidArg "targetFps" "Frame rate must be zero or at least one FPS; zero means uncapped."

    let isSoftware = defaultArg isSoftware (fun () -> false)
    let ready = new LatestFrame<CompletedFrame>()
    let changed = new SemaphoreSlim(0, 1)
    let wakeGate = Lock()
    let cancellation = new CancellationTokenSource()
    let token = cancellation.Token
    let frameCancellation = new CancellationTokenSource()
    let mutable worker: Task = Task.CompletedTask

    [<VolatileField>]
    let mutable failure: exn option = None

    let mutable started = false
    let mutable shutdown: Lazy<Task> option = None

    let run () =
        task {
            try
                let mutable previous = None
                let mutable unavailable = false
                let mutable lastStartedAt = 0L
                let mutable lastActive = false
                let mutable sequence = 0L

                while not token.IsCancellationRequested do
                    let capturedAt = Stopwatch.GetTimestamp()
                    let request = capture ()
                    let captureMs = Stopwatch.GetElapsedTime(capturedAt).TotalMilliseconds

                    let freshInput =
                        previous
                        |> Option.exists (fun last -> request.InputChangedAt <> last.InputChangedAt)

                    let active = request.MotionActive || freshInput

                    let pendingWait =
                        match previous with
                        | Some last when unavailable ->
                            if FrameRequest.viewport request = FrameRequest.viewport last then
                                Double.PositiveInfinity
                            else
                                0.
                        | Some last when not request.Animating || request.IsSettledSleep ->
                            if FrameRequest.sameRender request last then
                                Double.PositiveInfinity
                            else
                                0.
                        | Some last when targetFps > 0. ->
                            // Give a fresh publication the first slot from calm, then pace subsequent updates.
                            let immediate =
                                last.IsSettledSleep
                                || FrameRequest.viewport request <> FrameRequest.viewport last
                                || (freshInput && (not last.Animating || not lastActive))

                            if immediate then
                                0.
                            else
                                let fps = FramePacing.target request.State.Mode (isSoftware ()) active targetFps
                                1000. / fps - Stopwatch.GetElapsedTime(lastStartedAt).TotalMilliseconds
                        | _ -> 0.

                    if not request.HasViewport then
                        previous <- None
                        do! changed.WaitAsync(token)
                    elif Double.IsPositiveInfinity pendingWait then
                        do! changed.WaitAsync(token)
                    elif pendingWait > 0. then
                        let! _ =
                            changed.WaitAsync(TimeSpan.FromMilliseconds(Math.Ceiling pendingWait), token)

                        ()
                    else
                        let startedAt = Stopwatch.GetTimestamp()
                        lastStartedAt <- startedAt
                        lastActive <- active
                        let! viewport = render request frameCancellation.Token

                        unavailable <-
                            match viewport with
                            | RenderedViewport.Frame _ -> false
                            | RenderedViewport.Unavailable -> true

                        let elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                        sequence <- sequence + 1L

                        let frame =
                            {
                                Request = request
                                Viewport = viewport
                                RenderMilliseconds = elapsed
                                Sequence = sequence
                                CapturedAt = capturedAt
                                CompletedAt = Stopwatch.GetTimestamp()
                                CaptureMilliseconds = captureMs
                            }

                        if token.IsCancellationRequested then
                            (frame :> IDisposable).Dispose()
                        elif ready.Publish frame then
                            notify ()

                        previous <- Some request
            with
            | :? OperationCanceledException when token.IsCancellationRequested -> ()
            // boundary: Stop frame production and publish the render fault to the client.
            | error ->
                failure <- Some error
                failed ()
        }

    let close grace =
        let pending =
            Galatea.Sync.withLock wakeGate (fun () ->
                match shutdown with
                | Some pending -> pending
                | None ->
                    let pending =
                        lazy
                            (task {
                                try
                                    use timeout = new CancellationTokenSource()

                                    let grace =
                                        match grace with
                                        | Some token -> token
                                        | None ->
                                            timeout.CancelAfter(TimeSpan.FromSeconds 1.)
                                            timeout.Token

                                    let stopping = cancellation.CancelAsync()
                                    let frameStopping = [| Task.CompletedTask |]
                                    let mutable primary: ExceptionDispatchInfo option = None

                                    let recordFault key error =
                                        match primary with
                                        | None -> primary <- Some(ExceptionDispatchInfo.Capture error)
                                        | Some first -> first.SourceException.Data[key] <- error

                                    let expiry =
                                        grace.Register(fun () ->
                                            Volatile.Write(&frameStopping[0], frameCancellation.CancelAsync()))

                                    try
                                        try
                                            do! stopping
                                        // boundary: Join the frame worker before disposing shared resources and rethrowing.
                                        with error ->
                                            recordFault "Cancellation" error

                                        try
                                            do! worker
                                        // boundary: Join frame cancellation and dispose shared resources before rethrowing.
                                        with error ->
                                            recordFault "Worker shutdown" error
                                    finally
                                        expiry.Dispose()

                                    try
                                        do! Volatile.Read(&frameStopping[0])
                                    // boundary: Dispose shared resources before propagating frame cancellation faults.
                                    with error ->
                                        recordFault "Frame cancellation" error

                                    primary |> Option.iter _.Throw()
                                finally
                                    (ready :> IDisposable).Dispose()
                                    changed.Dispose()
                                    frameCancellation.Dispose()
                                    cancellation.Dispose()
                            }
                            :> Task)

                    shutdown <- Some pending
                    pending)

        pending.Value

    member _.Wake() =
        Galatea.Sync.withLock wakeGate (fun () ->
            if shutdown.IsNone && changed.CurrentCount = 0 then
                changed.Release() |> ignore)

    member _.Take() = ready.Take()
    member _.Failure = failure

    member _.Start() =
        Galatea.Sync.withLock wakeGate (fun () ->
            ObjectDisposedException.ThrowIf(shutdown.IsSome, "FrameCoordinator")

            if started then
                invalidOp "Frame coordinator is already started."

            worker <- Task.Run(Func<Task>(fun () -> run () :> Task))
            started <- true)

    member internal _.StopAsync(grace: CancellationToken) = close (Some grace)

    member _.CloseAsync() = close None

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.CloseAsync())
