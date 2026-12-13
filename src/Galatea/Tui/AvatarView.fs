namespace Galatea.Tui

open System
open System.Diagnostics
open System.Numerics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea.Avatar
open Galatea.Terminal

[<RequireQualifiedAccess>]
[<NoComparison>]
type AvatarAction =
    | ToggleUiOverlay
    | SetUiHidden of bool
    | ToggleDiagnostics
    | CycleComposition
    | ResetCamera
    | Orbit of yaw: float32 * pitch: float32
    | Drag of rows: int * dx: int * dy: int
    | Zoom of float32
    | SetPan of Vector3

[<NoComparison>]
type AvatarCamera =
    {
        yaw: float32
        pitch: float32
        zoom: float32
        pan: Vector3
        composition: Composition
    }

[<RequireQualifiedAccess>]
type StageDisplay =
    | Companion of CellDisplay
    | Pmx of mode: AvatarRenderMode * preferredGraphics: AvatarDisplay option

[<NoComparison>]
type AvatarInteraction =
    {
        uiHidden: bool
        diagnostics: bool
        graphicsShortcut: AvatarDisplay option
        camera: AvatarCamera
    }

module internal AvatarInteraction =
    let pmxBackdropActive columns rows =
        columns >= 20 && rows >= 6 && WorkerProtocol.validDimensions columns rows

    let private cameraFromScene (scene: SceneState) =
        {
            yaw = scene.Yaw
            pitch = scene.Pitch
            zoom = scene.Zoom
            pan = scene.Pan
            composition = scene.Composition
        }

    let applyToScene avatar (scene: SceneState) =
        { scene with
            Yaw = avatar.camera.yaw
            Pitch = avatar.camera.pitch
            Zoom = avatar.camera.zoom
            Pan = avatar.camera.pan
            Composition = avatar.camera.composition
        }

    let automaticGraphics (capabilities: TerminalCapabilities option) =
        match capabilities with
        | Some caps when not caps.RemoteSession && not caps.Multiplexed ->
            if caps.KittyGraphics then Some AvatarDisplay.Kitty
            elif caps.Sixel then Some AvatarDisplay.Sixel
            else None
        | _ -> None

    let private renderMode display automatic =
        match display with
        | AvatarDisplay.Auto -> automatic |> Option.defaultValue (AvatarRenderMode.Cell CellDisplay.Chars)
        | AvatarDisplay.Cell display -> AvatarRenderMode.Cell display
        | AvatarDisplay.Kitty -> AvatarRenderMode.Graphics
        | AvatarDisplay.Sixel -> AvatarRenderMode.Sixel

    let initial =
        {
            uiHidden = false
            diagnostics = false
            graphicsShortcut = None
            camera = cameraFromScene Scene.initial
        }

    let display preferred (pmx: AvatarOptions option) (companion: CompanionOptions) =
        match pmx with
        | None -> StageDisplay.Companion companion.Display
        | Some options ->
            let preferred =
                match options.Display with
                | AvatarDisplay.Kitty
                | AvatarDisplay.Sixel -> Some options.Display
                | _ -> preferred

            StageDisplay.Pmx(
                renderMode options.Display (Option.map (fun mode -> renderMode mode None) preferred),
                preferred
            )

    let nextPmxDisplay current preferred =
        match current with
        | AvatarRenderMode.Cell CellDisplay.Braille -> defaultArg preferred (AvatarDisplay.Cell CellDisplay.Chars)
        | AvatarRenderMode.Cell display -> AvatarDisplay.Cell display.Next
        | AvatarRenderMode.Graphics
        | AvatarRenderMode.Sixel -> AvatarDisplay.Cell CellDisplay.Chars

    let update action avatar =
        let camera = avatar.camera

        let changeCamera change =
            { avatar with
                camera = applyToScene avatar Scene.initial |> change |> cameraFromScene
            }

        match action with
        | AvatarAction.ToggleUiOverlay ->
            { avatar with
                uiHidden = not avatar.uiHidden
            }
        | AvatarAction.SetUiHidden hidden -> { avatar with uiHidden = hidden }
        | AvatarAction.ToggleDiagnostics ->
            { avatar with
                diagnostics = not avatar.diagnostics
            }
        | AvatarAction.CycleComposition ->
            let composition =
                match camera.composition with
                | Composition.UpperBody -> Composition.Close
                | Composition.Close -> Composition.Full
                | Composition.Full -> Composition.UpperBody

            { avatar with
                camera =
                    { camera with
                        composition = composition
                        zoom = 1.f
                        pan = Vector3.Zero
                        pitch = 0.f
                    }
            }
        | AvatarAction.ResetCamera ->
            { avatar with
                camera = cameraFromScene Scene.initial
            }
        | AvatarAction.Orbit(yaw, pitch) ->
            let zoom = max 1.f camera.zoom
            changeCamera (CameraInput.orbit (yaw / zoom) (pitch / zoom))
        | AvatarAction.Drag(rows, dx, dy) -> changeCamera (CameraInput.drag rows dx dy)
        | AvatarAction.Zoom notches -> changeCamera (CameraInput.zoom notches)
        | AvatarAction.SetPan pan ->
            { avatar with
                camera = { camera with pan = pan }
            }

[<RequireQualifiedAccess>]
[<NoComparison>]
type internal StageAction =
    | Avatar of AvatarAction
    | PanAvatar of int * int * int * int
    | FocusComposer
    | CyclePmxDisplay
    | ToggleColor
    | SetCompanionDisplay of CellDisplay

/// Client-owned presentation. It cannot submit messages or change Runtime state.
type internal AvatarView
    (
        options: AvatarOptions,
        renderer: IAvatarRenderer,
        invalidate: unit -> unit,
        ?measurements: FrameMeasurements,
        ?getTimestamp: unit -> int64
    ) =
    let getTimestamp = defaultArg getTimestamp Stopwatch.GetTimestamp

    let mutable animation = Scene.initial
    let mutable performance: StagePerformance option = None

    let mutable cellPixelWidth, cellPixelHeight = 8, 16

    let inputs =
        RenderInputs(
            animation,
            {
                Anchor = getTimestamp ()
                Seconds = 0.
                Paused = false
            },
            0,
            0,
            cellPixelWidth,
            cellPixelHeight,
            getTimestamp
        )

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
    let mutable pendingHit: (float32 * Vector2) option = None
    let fpsWindow = Stopwatch.StartNew()
    let mutable lastSequence = 0L
    let mutable renderFps, renderMs = 0, 0.

    let publishScene () =
        match performance with
        | Some performance when not awaitingResizeScrims ->
            let renderRows =
                if AvatarInteraction.pmxBackdropActive columns rows then
                    rows
                else
                    0

            publishedSize <- struct (columns, rows)

            if
                inputs.Publish(
                    animation,
                    { performance.Timeline with
                        Seconds = performance.Timeline.Seconds - performance.ParkedSeconds
                    },
                    columns,
                    renderRows,
                    cellPixelWidth,
                    cellPixelHeight,
                    sleepAt = performance.SleepAt,
                    ?clickGaze = clickGaze,
                    scrims = scrims,
                    agentActive = performance.AgentActive
                )
            then
                coordinator.Wake()
        | _ -> ()

    let isParked (request: FrameRequest) =
        not awaitingResizeScrims
        && (not request.HasViewport
            || (request.IsSettledSleep
                && Option.exists (FrameRequest.sameRender request) acceptedSettled))

    let reactToHit worldY gaze =
        pendingHit <- Some(worldY, gaze)
        invalidate ()

    member _.Start() = coordinator.Start()
    member _.Options = options


    member _.Pan(width, height, dx, dy, state) =
        (renderer.Pan(width, height, dx, dy, state)).Pan

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let cw, ch = capabilities.CellPixels |> Option.defaultValue (8, 16)
        cellPixelWidth <- Math.Clamp(cw, 1, 128)
        cellPixelHeight <- Math.Clamp(ch, 1, 255)

        if awaitingResizeScrims then
            scrims <- []
            awaitingResizeScrims <- false

        publishScene ()

    member _.Publish
        (
            width,
            height,
            avatar: AvatarInteraction,
            mode: AvatarRenderMode,
            color: StageColor,
            directive: StagePerformance,
            palette: TerminalPalette,
            scrimsFollow: bool
        ) =
        let previousVisual = animation.Visual
        let resized = struct (width, height) <> publishedSize
        columns <- width
        rows <- height

        let previous = performance
        performance <- Some directive
        let now = directive.Now - directive.ParkedSeconds

        let woke =
            previous |> Option.exists (fun previous -> previous.WakeAt <> directive.WakeAt)

        if directive.IdentityChanged || woke then
            lastDirectorAction <- None
            clickGaze <- None

            animation <-
                { animation with
                    Action = Action.Idle
                    ActionStart = now
                    SpeakingUntil = 0.
                }

        let output = directive.Output
        let pmx = AvatarDirector.toPmxDirective output

        let action = pmx.Action

        let newAction =
            action.IsSome
            && (action <> lastDirectorAction || output.TransitionStartedAt = directive.Now)

        lastDirectorAction <- action

        if newAction then
            clickGaze <- None

        animation <-
            { animation with
                SpeakingUntil = if pmx.Speaking then Double.MaxValue else 0.
                Expression = pmx.Expression
                Gaze = pmx.Gaze
                Fatigue = pmx.Fatigue
                Action = if newAction then action.Value else animation.Action
                ActionStart = if newAction then now else animation.ActionStart
            }

        match pendingHit with
        | Some(worldY, gaze) ->
            pendingHit <- None
            clickGaze <- Some gaze

            animation <-
                { animation with
                    Action =
                        if worldY > renderer.ModelHeight * 0.8f then
                            Action.Nod
                        else
                            Action.Wave
                    ActionStart = now
                }
        | None -> ()

        let struct (backdrop, foreground) = TerminalTheme.stageColors palette

        animation <-
            { AvatarInteraction.applyToScene avatar animation with
                Mode = mode
                Color = color
                BackdropColor = GlyphFitter.rgbWord backdrop
                ForegroundColor = GlyphFitter.rgbWord foreground
                PresenceStart = directive.WakeAt
                PresenceFrom = directive.WakeFrom
            }

        if animation.Visual <> previousVisual then
            image <- None
            acceptedSettled <- None
            measurements |> Option.iter _.Clear()

            match animation.Mode with
            | AvatarRenderMode.Cell _ -> scrims <- []
            | _ -> ()

        awaitingResizeScrims <-
            resized
            && scrimsFollow
            && AvatarInteraction.pmxBackdropActive width height
            && (animation.Mode = AvatarRenderMode.Graphics
                || animation.Mode = AvatarRenderMode.Sixel)
            && AvatarPresence.isSettledSleep (AvatarPresence.atTime now directive.SleepAt animation)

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

            match completed.Viewport with
            | RenderedViewport.Unavailable when FrameRequest.viewport current = FrameRequest.viewport completed.Request ->
                image <- None
                acceptedSettled <- None
                renderFps <- 0
                renderMs <- 0.
                fpsWindow.Reset()
                measurements |> Option.iter _.Clear()
            | RenderedViewport.Frame cells when
                current.State.Visual = animation.Visual
                && FrameAcceptance.accepts current completed.Request
                ->
                image <- Some(TerminalFrame.Image cells)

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
            | _ -> ()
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

    member _.RenderDiagnostics(columns, avatar: AvatarInteraction, palette: TerminalPalette) =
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

            let overlay = Ui.spans Ellipsis ([ heading ] :: body)

            overlay
            |> Ui.fixedWidth (min (UiMeasure.width overlay) (max 1 (columns - 4)))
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
        (
            width: int,
            height: int,
            avatar: AvatarInteraction,
            dispatch: StageAction -> unit,
            onHit: unit -> unit,
            palette: TerminalPalette
        ) =
        let image = image
        let mode = animation.Mode

        let displayed =
            image
            |> Option.filter (fun frame -> frame.Width = width && frame.Height = height)

        let struct (struct (r, g, b), _) = TerminalTheme.stageColors palette
        let background = Rgb(r, g, b)

        let act action = dispatch (StageAction.Avatar action)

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
                                && (match mode, frame.GraphicsFormat with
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
        |> Ui.key "avatar:stage"
        |> Ui.region "avatar"
        |> Ui.fill
        |> Ui.bind (fun bindings ->
            let pan dx dy () =
                dispatch (StageAction.PanAvatar(width, height, dx, dy))

            if avatar.uiHidden then
                AvatarView.ConfigureCameraKeys(bindings, act)
                bindings.Bind("Shift+Left", pan -6 0)
                bindings.Bind("Shift+Right", pan 6 0)
                bindings.Bind("Shift+Up", pan 0 -3)
                bindings.Bind("Shift+Down", pan 0 3)

                TerminalKeys.configureStage
                    bindings
                    (fun () -> dispatch (StageAction.CyclePmxDisplay))
                    (fun () -> dispatch (StageAction.ToggleColor))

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

                        onHit ()
                        reactToHit worldY gaze
                    | None when not avatar.uiHidden -> dispatch (StageAction.FocusComposer)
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

        try
            // WorkerRenderer stays dormant until the view starts rendering.
            let renderer = new WorkerRenderer(options)
            new AvatarView(options, renderer, invalidate, ?measurements = measurements)
        // boundary: Until the renderer starts, the measurements are the only acquired resource.
        with _ ->
            measurements |> Option.iter (fun value -> (value :> IDisposable).Dispose())
            reraise ()
