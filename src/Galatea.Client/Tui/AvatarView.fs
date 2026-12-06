namespace Galatea.Tui

open System
open System.Diagnostics
open System.Numerics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

/// Client-owned presentation. It cannot submit messages or change Runtime state.
type internal AvatarView
    (
        options: AvatarOptions,
        renderer: IAvatarRenderer,
        invalidate: unit -> unit,
        ?measurements: FrameMeasurements,
        ?inactivitySleepSeconds: float,
        ?getTimestamp: unit -> int64
    ) =
    let getTimestamp = defaultArg getTimestamp Stopwatch.GetTimestamp

    let sleepSeconds =
        defaultArg inactivitySleepSeconds AvatarDirector.defaultSleepSeconds

    let runner = AvatarDirectorRunner(sleepSeconds, getTimestamp = getTimestamp)
    let liveClock = runner.Clock.Snapshot
    let mutable poseClock = liveClock

    let mutable animation = Scene.initial

    let mutable agentActive = false

    let mutable cellPixelWidth, cellPixelHeight = 8, 16

    let inputs =
        RenderInputs(animation, poseClock, 0, 0, cellPixelWidth, cellPixelHeight, getTimestamp)

    let coordinator =
        new FrameCoordinator(
            inputs.Capture,
            (fun request token -> renderer.Render(request, token)),
            invalidate,
            invalidate,
            60.,
            isSoftware = (fun () -> renderer.IsSoftware)
        )

    let close =
        lazy
            (task {
                use grace = new CancellationTokenSource(WorkerProcess.deadlines.Shutdown)

                let mutable coordinatorFailure = None

                try
                    do! coordinator.StopAsync grace.Token
                // boundary: Close the renderer and measurements even if the coordinator fails to stop.
                with failure ->
                    coordinatorFailure <- Some(ExceptionDispatchInfo.Capture failure)

                try
                    do! renderer.CloseAsync grace.Token
                finally
                    measurements |> Option.iter (fun value -> (value :> IDisposable).Dispose())

                coordinatorFailure |> Option.iter (fun error -> error.Throw())
            }
            :> Task)

    let mutable image: TerminalFrame.Image option = None
    let mutable columns, rows = 0, 0
    let mutable publishedSize = struct (0, 0)
    let mutable scrims: GraphicsScrim list = []
    let mutable awaitingResizeScrims = false
    let mutable acceptedSettled: FrameRequest option = None
    let mutable lastDirectorAction = None
    let mutable reported = false
    let mutable clickGaze: Vector2 option = None
    let fpsWindow = Stopwatch.StartNew()
    let mutable lastSequence = 0L
    let mutable renderFps, renderMs = 0, 0.

    let sleepDeadline () =
        if runner.IsActive then
            Double.PositiveInfinity
        else
            poseClock.At runner.LastActiveTimestamp + sleepSeconds

    let poseAt timestamp =
        AvatarPresence.atTime (poseClock.At timestamp) (sleepDeadline ()) animation

    let noteActivity timestamp =
        let current = poseAt timestamp

        if current.Presence = AvatarPresence.Sleeping then
            poseClock <-
                { poseClock with
                    Anchor = timestamp
                    Seconds = current.Time
                }

            animation <-
                { animation with
                    Action = Action.Idle
                    ActionStart = current.Time
                    Presence = AvatarPresence.Awake
                    PresenceStart = current.Time
                    PresenceFrom = AvatarPresence.sleepWeight current
                }

        runner.NotifyUserActivity timestamp

        if awaitingResizeScrims then
            scrims <- []
            awaitingResizeScrims <- false

    let publishScene () =
        if not awaitingResizeScrims then
            let renderRows =
                if TerminalLayout.pmxBackdropActive columns rows then
                    rows
                else
                    0

            publishedSize <- struct (columns, rows)

            if
                inputs.Publish(
                    animation,
                    poseClock,
                    columns,
                    renderRows,
                    cellPixelWidth,
                    cellPixelHeight,
                    sleepAt = sleepDeadline (),
                    ?clickGaze = clickGaze,
                    scrims = scrims,
                    agentActive = agentActive
                )
            then
                coordinator.Wake()

    let isParked (request: FrameRequest) =
        not awaitingResizeScrims
        && (not request.HasViewport
            || (request.IsSettledSleep
                && Option.exists (FrameRequest.sameRender request) acceptedSettled))

    let reactToHit worldY gaze =
        let timestamp = getTimestamp ()
        noteActivity timestamp
        clickGaze <- Some gaze

        animation <-
            { animation with
                Action =
                    if worldY > renderer.ModelHeight * 0.8f then
                        Galatea.Avatar.Action.Nod
                    else
                        Galatea.Avatar.Action.Wave
                ActionStart = poseClock.At timestamp
            }

        publishScene ()
        invalidate ()

    member _.Start() = coordinator.Start()
    member _.Options = options


    member _.Pan(width, height, dx, dy, state) =
        (renderer.Pan(width, height, dx, dy, state)).Pan

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let cw, ch = capabilities.CellPixels |> Option.defaultValue (8, 16)
        cellPixelWidth <- Math.Clamp(cw, 1, 128)
        cellPixelHeight <- Math.Clamp(ch, 1, 255)

    member _.NotifyUserActivity() =
        noteActivity (getTimestamp ())
        publishScene ()

    member _.Publish
        (
            width,
            height,
            avatar: AvatarInteraction,
            snapshot: ClientSnapshot,
            ?palette: TerminalPalette,
            ?scrimsFollow: bool
        ) =
        let previousVisual = animation.Visual
        let resized = struct (width, height) <> publishedSize
        columns <- width
        rows <- height

        let timestamp = getTimestamp ()
        let now = liveClock.At timestamp

        let struct (input, output, changed) =
            runner.Publish(timestamp, DirectorInput.project snapshot, noteActivity)

        agentActive <- input.IsThinking || input.IsRunningTool || input.IsStreaming

        let pose = poseAt timestamp

        if changed then
            lastDirectorAction <- None
            clickGaze <- None

            animation <-
                { animation with
                    Action = Action.Idle
                    ActionStart = pose.Time
                    SpeakingUntil = 0.
                }

        let directive = AvatarDirector.toPmxDirective output

        let action = directive.Action

        let newAction =
            action.IsSome
            && (action <> lastDirectorAction || output.TransitionStartedAt = now)

        lastDirectorAction <- action

        if newAction then
            clickGaze <- None

        animation <-
            { animation with
                SpeakingUntil = if directive.Speaking then Double.MaxValue else 0.
                Expression = directive.Expression
                Gaze = directive.Gaze
                Fatigue = directive.Fatigue
                Action = if newAction then action.Value else animation.Action
                ActionStart = if newAction then pose.Time else animation.ActionStart
            }

        animation <- AvatarInteraction.applyToScene avatar animation

        palette
        |> Option.iter (fun palette ->
            let struct (backdrop, foreground) = TerminalTheme.stageColors palette

            animation <-
                { animation with
                    BackdropColor = GlyphFitter.rgbWord backdrop
                    ForegroundColor = GlyphFitter.rgbWord foreground
                })

        if animation.Visual <> previousVisual then
            image <- None
            acceptedSettled <- None
            measurements |> Option.iter _.Clear()

            match animation.Mode with
            | AvatarRenderMode.Cell _ -> scrims <- []
            | _ -> ()

        awaitingResizeScrims <-
            resized
            && defaultArg scrimsFollow false
            && TerminalLayout.pmxBackdropActive width height
            && (animation.Mode = AvatarRenderMode.Graphics
                || animation.Mode = AvatarRenderMode.Sixel)
            && AvatarPresence.isSettledSleep pose

        if resized && not awaitingResizeScrims then
            scrims <- []

        publishScene ()

    member _.PublishScrims(width, height, drawnScrims) =
        if width = columns && height = rows then
            match animation.Mode with
            | AvatarRenderMode.Graphics
            | AvatarRenderMode.Sixel -> scrims <- drawnScrims
            | _ -> scrims <- []

            awaitingResizeScrims <- false
            publishScene ()

    member _.BeforeFrame() =
        if rows = 0 then
            measurements |> Option.iter _.Clear()

        let completed = coordinator.Take()
        let current = inputs.Capture()

        match completed with
        | Some completed ->
            use owned = completed

            if completed.Cells.IsUnavailable then
                if FrameRequest.viewport current = FrameRequest.viewport completed.Request then
                    image <- None
                    acceptedSettled <- None
                    renderFps <- 0
                    renderMs <- 0.
                    fpsWindow.Reset()
                    measurements |> Option.iter _.Clear()
            elif
                current.State.Visual = animation.Visual
                && FrameAcceptance.accepts current completed.Request
            then
                image <- Some(TerminalFrame.Image completed.Cells)

                acceptedSettled <-
                    if completed.Request.IsSettledSleep then
                        Some completed.Request
                    else
                        None

                renderMs <- completed.RenderMilliseconds

                if not awaitingResizeScrims then
                    measurements |> Option.iter (fun value -> value.Select completed)

                if not fpsWindow.IsRunning then
                    lastSequence <- completed.Sequence
                    fpsWindow.Start()
                elif fpsWindow.Elapsed.TotalSeconds >= 0.5 then
                    renderFps <-
                        int (Math.Round(float (completed.Sequence - lastSequence) / fpsWindow.Elapsed.TotalSeconds))

                    lastSequence <- completed.Sequence
                    fpsWindow.Restart()
        | None -> ()

        if isParked current then
            renderFps <- 0
            fpsWindow.Reset()

        match coordinator.Failure with
        | Some error when not reported ->
            reported <- true
            image <- None
            Some("Avatar disabled: " + error.Message)
        | _ -> None

    member _.FrameCompleted(timing) =
        measurements |> Option.iter (fun value -> value.Observe timing)

    member _.RenderDiagnostics(avatar: AvatarInteraction, palette: TerminalPalette) =
        if avatar.diagnostics && not avatar.uiHidden then
            let request = inputs.Capture()
            let state = AvatarInteraction.applyToScene avatar request.State

            let rate =
                if isParked request then
                    "parked (0 fps)"
                else
                    $"{renderFps} fps"

            let device = if renderer.IsSoftware then "CPU" else "GPU"

            let composition =
                match state.Composition with
                | Composition.Full -> "Full"
                | Composition.UpperBody -> "UpperBody"
                | Composition.Close -> "Close"

            let action =
                match state.Action with
                | Action.Idle -> "Idle"
                | Action.Wave -> "Wave"
                | Action.Nod -> "Nod"
                | Action.Dance -> "Dance"

            let expression =
                match state.Expression with
                | Expression.Neutral -> "Neutral"
                | Expression.Happy -> "Happy"
                | Expression.Surprise -> "Surprise"
                | Expression.Shy -> "Shy"
                | Expression.Troubled -> "Troubled"

            let details =
                [
                    $"{device} {rate} / {renderMs:F1} ms"
                    $"{composition} / {state.Zoom * 100.f:F0}%% · {action} / {expression}"
                    renderer.Description
                    "Drag orbit · Right-drag pan · Wheel zoom"
                ]

            let heading = Ui.span "GALATEA / AVATAR" (TerminalTheme.foreground palette.Accent)

            let body =
                details
                |> List.map (fun text -> [ Ui.span text (TerminalTheme.foreground palette.Muted) ])

            Ui.spans Ellipsis ([ heading ] :: body)
            |> Ui.fixedWidth (details |> List.map TextWidth.measure |> List.max)
            |> Ui.fixedHeight (List.length details + 1)
            |> Some
        else
            None

    static member ConfigureCameraKeys(bindings: Bindings, act: AvatarAction -> unit) =
        bindings.Bind(KeyPress.Of Key.Tab, fun () -> act AvatarAction.CycleComposition)
        bindings.Bind(KeyPress.Of Key.Left, fun () -> act (AvatarAction.Orbit(-0.15f, 0.f)))
        bindings.Bind(KeyPress.Of Key.Right, fun () -> act (AvatarAction.Orbit(0.15f, 0.f)))
        bindings.Bind(KeyPress.Of Key.Up, fun () -> act (AvatarAction.Orbit(0.f, 0.10f)))
        bindings.Bind(KeyPress.Of Key.Down, fun () -> act (AvatarAction.Orbit(0.f, -0.10f)))
        bindings.Bind("+", fun () -> act (AvatarAction.Zoom 1.f))
        bindings.Bind("-", fun () -> act (AvatarAction.Zoom -1.f))

    member _.RenderBackdrop
        (width: int, height: int, avatar: AvatarInteraction, dispatch: ClientAction -> unit, palette: TerminalPalette)
        =
        let image = image

        let displayed =
            image
            |> Option.filter (fun frame -> frame.Width = width && frame.Height = height)

        let struct (struct (r, g, b), _) = TerminalTheme.stageColors palette
        let background = Rgb(r, g, b)

        let act action = dispatch (ClientAction.Avatar action)

        Ui.canvas
            {
                Measure = fun _ -> height
                Focusable = avatar.uiHidden
                Draw =
                    fun painter ->
                        let useGraphics =
                            displayed
                            |> Option.exists (fun frame ->
                                frame.HasGraphics
                                && (match avatar.mode, frame.GraphicsFormat with
                                    | AvatarRenderMode.Graphics, GraphicsFormat.KittyPng
                                    | AvatarRenderMode.Sixel, GraphicsFormat.SixelDcs -> true
                                    | _ -> false))

                        match displayed with
                        | Some frame -> frame.Draw(painter, enableGraphics = useGraphics)
                        | None ->
                            painter.FillAll(Style.Default |> Style.withBackground background)

                            let message =
                                if image.IsNone then
                                    "Loading avatar..."
                                else
                                    "Resizing avatar..."

                            painter.Write(2, height - 2, message, TerminalTheme.foreground palette.Muted)
                            |> ignore
            }
        |> Ui.noSelect
        |> Ui.key AvatarControl.Stage.key
        |> Ui.inRegion FocusRegion.Avatar
        |> Ui.fill
        |> Ui.bind (fun bindings ->
            let pan dx dy () =
                dispatch (ClientAction.PanAvatar(width, height, dx, dy))

            if avatar.uiHidden then
                AvatarView.ConfigureCameraKeys(bindings, act)
                bindings.Bind("Shift+Left", pan -6 0)
                bindings.Bind("Shift+Right", pan 6 0)
                bindings.Bind("Shift+Up", pan 0 -3)
                bindings.Bind("Shift+Down", pan 0 3)

                TerminalKeys.configureStage
                    bindings
                    (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.CyclePmxDisplay))
                    (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))

                    (Some(fun () -> act AvatarAction.ResetCamera))

            bindings.Wheel <- Some(fun delta _ -> act (AvatarAction.Zoom(-float32 delta / 3.f)))

            let hit (args: MouseArgs) =
                displayed
                |> Option.bind (fun frame ->
                    let struct (material, worldY) = frame.Hit(args.LocalColumn, args.LocalRow)
                    if material >= 0 then Some worldY else None)

            bindings.DoubleClick <-
                Some(fun args ->
                    if args.ClickCount % 2 = 0 && (hit args).IsSome then
                        act AvatarAction.ResetCamera)

            bindings.Click <-
                Some(fun args ->
                    match hit args with
                    | Some worldY ->
                        let gaze =
                            Vector2(
                                float32 args.LocalColumn / float32 width * 2.f - 1.f,
                                1.f - float32 args.LocalRow / float32 height * 2.f
                            )

                        reactToHit worldY gaze
                    | None when not avatar.uiHidden -> dispatch (ClientAction.FocusRegion FocusRegion.Composer)
                    | None -> ())

            let drag forcePan (start: MouseArgs) =
                let panning = forcePan || start.Modifiers.HasFlag Modifiers.Shift
                let mutable prior = start

                let move (next: MouseArgs) =
                    let dx, dy = next.Column - prior.Column, next.Row - prior.Row

                    if prior.Bounds = next.Bounds && (dx <> 0 || dy <> 0) then
                        if panning then
                            pan dx dy ()
                        else
                            act (AvatarAction.Drag(height, dx, dy))

                    prior <- next

                Some
                    {
                        Move = move
                        Finish = move
                        Wheel = None
                    }

            bindings.Drag <- Some(drag false)
            bindings.RightDrag <- Some(drag true))

    member _.CloseAsync() = close.Value

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.CloseAsync())

module internal AvatarView =
    let create options invalidate =
        let measurements =
            Environment.GetEnvironmentVariable("GALATEA_FRAME_METRICS")
            |> Option.ofObj
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.map (fun path -> new FrameMeasurements(path))

        new AvatarView(options, new WorkerRenderer(options), invalidate, ?measurements = measurements)
