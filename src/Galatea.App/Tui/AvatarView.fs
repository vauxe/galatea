namespace Galatea.Tui

open System
open System.Diagnostics
open System.Numerics
open System.Threading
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
        ?inactivitySleepSeconds: float
    ) =
    let clock = AnimationClock()
    let inactivitySleepSeconds = defaultArg inactivitySleepSeconds 30.

    let mutable animation =
        { Scene.initial with
            Presence = AvatarPresence.Sleeping
            PresenceStart = -10.
            PresenceFrom = 1.f }

    let mutable lastActive = 0.
    let mutable activeUi = false
    let mutable windowFocused = true

    let mutable cellPixelWidth, cellPixelHeight = 8, 16

    let inputs =
        RenderInputs(animation, clock.Snapshot, 0, 0, cellPixelWidth, cellPixelHeight)

    let coordinator =
        new FrameCoordinator(
            inputs.Capture,
            (fun request token -> renderer.Render(request, token)),
            invalidate,
            invalidate,
            60.
        )

    let mutable image: TerminalFrame.Image option = None
    let mutable columns, rows = 0, 0
    let mutable scrims: GraphicsScrim list = []
    let mutable tracker = AvatarDirectorBridge.initial
    let mutable director = AvatarDirector.initial
    let mutable lastDirectorAction = None
    let mutable reported = false
    let mutable clickGaze: Vector2 option = None
    let fpsWindow = Stopwatch.StartNew()
    let mutable lastSequence = 0L
    let mutable renderFps, renderMs = 0, 0.

    let sleepDeadline () =
        if activeUi then
            Double.PositiveInfinity
        else
            let inactiveAt = max lastActive (SceneState.actionEndsAt animation)
            let deadline = inactiveAt + inactivitySleepSeconds

            if animation.Presence = AvatarPresence.Awake && animation.PresenceFrom > 0.f then
                // A new sleep transition starts at zero weight, so let the wake finish first.
                max deadline (animation.PresenceStart + AvatarPresence.wakeSettlesAfter)
            else
                deadline

    let wake time =
        let current = AvatarPresence.atTime time (sleepDeadline ()) animation

        if current.Presence = AvatarPresence.Sleeping then
            animation <-
                { animation with
                    Presence = AvatarPresence.Awake
                    PresenceStart = time
                    PresenceFrom = AvatarPresence.sleepWeight current }

    let noteActivity now =
        wake now
        lastActive <- now

    let publishScene () =
        if
            inputs.Publish(
                animation,
                clock.Snapshot,
                columns,
                rows,
                cellPixelWidth,
                cellPixelHeight,
                sleepAt = sleepDeadline (),
                ?clickGaze = clickGaze,
                scrims = scrims
            )
        then
            coordinator.Wake()

    let reactToHit worldY gaze =
        let now = clock.Time
        noteActivity now
        clickGaze <- Some gaze

        animation <-
            { animation with
                Action =
                    if worldY > renderer.ModelHeight * 0.8f then
                        Galatea.Avatar.Action.Nod
                    else
                        Galatea.Avatar.Action.Wave
                ActionStart = now }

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
        noteActivity clock.Time
        publishScene ()

    member _.Publish(width, height, avatar: AvatarInteraction, snapshot: ClientSnapshot) =
        if columns <> width || rows <> height then
            scrims <- []

        columns <- width
        rows <- height

        if snapshot.windowFocused && not windowFocused then
            noteActivity clock.Time

        windowFocused <- snapshot.windowFocused

        let observation, nextTracker =
            AvatarDirectorBridge.observe
                clock.Time
                0
                (max 0. (clock.Time - lastActive))
                inactivitySleepSeconds
                snapshot
                tracker

        if tracker.Surface <> nextTracker.Surface || tracker.Session <> nextTracker.Session then
            lastDirectorAction <- None
            clickGaze <- None
            lastActive <- clock.Time
            activeUi <- false

            animation <-
                { animation with
                    Action = Action.Idle
                    ActionStart = clock.Time
                    SpeakingUntil = 0. }

        let observation =
            if tracker.Surface <> nextTracker.Surface || tracker.Session <> nextTracker.Session then
                { observation with
                    InactivitySeconds = 0. }
            else
                observation

        let observation =
            if observation.IsTypingComposer || observation.IsBrowsingPanel then
                { observation with
                    InactivitySleepSeconds = Double.PositiveInfinity }
            else
                observation

        let directorObservation =
            if avatar.uiHidden then
                { observation with
                    IsTypingComposer = false
                    IsBrowsingPanel = false }
            else
                observation

        let output, nextDirector =
            AvatarDirectorBridge.step directorObservation tracker nextTracker director

        tracker <- nextTracker
        director <- nextDirector
        let directive = AvatarDirector.toPmxDirective output
        clock.Paused <- avatar.paused || output.Paused || rows < 6 || columns < 20
        let now = clock.Time

        let active =
            observation.IsThinking
            || observation.IsRunningTool
            || observation.IsStreaming
            || observation.HasQuestion
            || observation.HasDestructiveConfirm
            || observation.IsTypingComposer
            || observation.IsBrowsingPanel

        if active then
            if image.IsNone && animation.Presence = AvatarPresence.Sleeping then
                animation <-
                    { animation with
                        Presence = AvatarPresence.Awake
                        PresenceStart = 0.
                        PresenceFrom = 0.f }
            else
                wake now

        if active || activeUi then
            lastActive <- now

        activeUi <- active

        if not observation.WindowFocused || directive.Presence = AvatarPresence.Sleeping then
            if animation.Presence <> AvatarPresence.Sleeping then
                animation <-
                    { animation with
                        Presence = AvatarPresence.Sleeping
                        PresenceStart = now
                        PresenceFrom =
                            if observation.WindowFocused then
                                AvatarPresence.sleepWeight animation
                            else
                                1.f }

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
                ActionStart = if newAction then now else animation.ActionStart }

        animation <- AvatarInteraction.applyToScene avatar animation
        publishScene ()

    member _.PublishScrims(width, height, drawnScrims) =
        if width = columns && height = rows then
            match animation.Mode with
            | AvatarRenderMode.Graphics
            | AvatarRenderMode.Sixel -> scrims <- drawnScrims
            | _ -> scrims <- []

            publishScene ()

    member _.BeforeFrame() =
        if rows = 0 then
            measurements |> Option.iter _.Clear()

        match coordinator.Take() with
        | Some completed ->
            use owned = completed

            if FrameAcceptance.accepts (inputs.Capture()) completed.Request then
                image <- Some(TerminalFrame.Image completed.Cells)
                renderMs <- completed.RenderMilliseconds
                measurements |> Option.iter (fun value -> value.Select completed)

                if fpsWindow.Elapsed.TotalSeconds >= 0.5 then
                    renderFps <-
                        int (Math.Round(float (completed.Sequence - lastSequence) / fpsWindow.Elapsed.TotalSeconds))

                    lastSequence <- completed.Sequence
                    fpsWindow.Restart()
        | None -> ()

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
            let state = AvatarInteraction.applyToScene avatar (inputs.Capture().State)

            let details =
                [ sprintf "GPU %d fps / %.1f ms" renderFps renderMs
                  sprintf "%A / %.0f%% · %A / %A" state.Composition (state.Zoom * 100.f) state.Action state.Expression
                  renderer.Description
                  "Drag orbit · Right-drag pan · Wheel zoom" ]

            let heading = Ui.span "GALATEA / AVATAR" (TerminalTheme.foreground palette.Accent)

            let body =
                details
                |> List.map (fun text -> [ Ui.span text (TerminalTheme.foreground palette.Muted) ])

            Ui.spans Ellipsis ([ heading ] :: body)
            |> Ui.fixedWidth (details |> List.map TextWidth.measure |> List.max)
            |> Ui.fixedHeight (List.length details + 1)
            |> Ui.frostedScrim palette.Scrim 0.76
            |> Ui.placed 2 1
            |> Some
        else
            None

    member _.RenderBackdrop
        (width: int, height: int, avatar: AvatarInteraction, dispatch: ClientAction -> unit, palette: TerminalPalette)
        =
        let image = image

        let displayed =
            image
            |> Option.filter (fun frame -> frame.Width = width && frame.Height = height)

        let background =
            if palette.RecessedWell = Color.Default then
                Rgb(7uy, 11uy, 16uy)
            else
                palette.RecessedWell

        let act action = dispatch (ClientAction.Avatar action)
        let showUi () = act (AvatarAction.SetUiHidden false)

        Ui.canvas
            { Measure = fun _ -> height
              Focusable = avatar.uiHidden
              Draw =
                fun painter ->
                    let useGraphics =
                        displayed
                        |> Option.exists (fun frame ->
                            frame.GraphicsPayload.IsSome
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
                        |> ignore }
        |> Ui.key AvatarControl.Stage.key
        |> Ui.inRegion FocusRegion.Avatar
        |> Ui.fill
        |> Ui.bind (fun bindings ->
            let pan dx dy () =
                dispatch (ClientAction.PanAvatar(width, height, dx, dy))

            if avatar.uiHidden then
                bindings.Bind(KeyPress.Of Key.Tab, fun () -> act AvatarAction.CycleComposition)
                bindings.Bind(KeyPress.Of Key.Space, fun () -> act AvatarAction.TogglePause)
                bindings.Bind(KeyPress.Of Key.Enter, showUi)
                bindings.Bind(KeyPress.Of Key.Left, fun () -> act (AvatarAction.Orbit(-0.15f, 0.f)))
                bindings.Bind(KeyPress.Of Key.Right, fun () -> act (AvatarAction.Orbit(0.15f, 0.f)))
                bindings.Bind(KeyPress.Of Key.Up, fun () -> act (AvatarAction.Orbit(0.f, 0.10f)))
                bindings.Bind(KeyPress.Of Key.Down, fun () -> act (AvatarAction.Orbit(0.f, -0.10f)))
                bindings.Bind("Shift+Left", pan -6 0)
                bindings.Bind("Shift+Right", pan 6 0)
                bindings.Bind("Shift+Up", pan 0 -3)
                bindings.Bind("Shift+Down", pan 0 3)
                bindings.Bind("+", fun () -> act (AvatarAction.Zoom 1.f))
                bindings.Bind("-", fun () -> act (AvatarAction.Zoom -1.f))

                bindings.Text <-
                    Some(fun text ->
                        if text = ClientKeys.avatarDisplayText then
                            act AvatarAction.CycleRenderMode
                        else
                            dispatch (ClientAction.TypeComposerText text)

                        true)

                bindings.Paste <-
                    Some(fun text ->
                        dispatch (ClientAction.PasteComposerText text)
                        true)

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
                    hit args
                    |> Option.iter (fun worldY ->
                        let gaze =
                            Vector2(
                                float32 args.LocalColumn / float32 width * 2.f - 1.f,
                                1.f - float32 args.LocalRow / float32 height * 2.f
                            )

                        reactToHit worldY gaze))

            let drag forcePan (start: MouseArgs) =
                let panning = forcePan || start.Modifiers.HasFlag Modifiers.Shift
                let mutable prior = start

                Some
                    { Move =
                        fun next ->
                            if prior.Bounds = next.Bounds then
                                let dx, dy = next.Column - prior.Column, next.Row - prior.Row

                                if panning then
                                    pan dx dy ()
                                else
                                    act (AvatarAction.Drag(height, dx, dy))

                            prior <- next
                      Finish = ignore }

            bindings.Drag <- Some(drag false)
            bindings.RightDrag <- Some(drag true))

    interface IDisposable with
        member _.Dispose() =
            try
                try
                    (coordinator :> IDisposable).Dispose()
                // boundary: Coordinator rethrows its recorded render fault on Dispose; AvatarView already observed it.
                with _ when coordinator.Failure.IsSome ->
                    ()
            finally
                try
                    renderer.Dispose()
                finally
                    measurements |> Option.iter (fun value -> (value :> IDisposable).Dispose())

module internal AvatarView =
    let create options invalidate =
        let adapter = new WorkerRenderer(options) :> IAvatarRenderer

        try
            let measurements =
                Environment.GetEnvironmentVariable("GALATEA_FRAME_METRICS")
                |> Option.ofObj
                |> Option.filter (String.IsNullOrWhiteSpace >> not)
                |> Option.map (fun path -> new FrameMeasurements(path))

            new AvatarView(options, adapter, invalidate, ?measurements = measurements)
        with _ ->
            adapter.Dispose()
            reraise ()
