namespace Galatea.Tui

open System
open System.Diagnostics
open System.Numerics
open System.Threading
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

/// One render worker owns Render; the UI owns camera updates and presentation.
type internal IAvatarRenderer =
    inherit IDisposable
    abstract Description: string
    abstract ModelHeight: float32
    abstract Render: FrameRequest * CancellationToken -> CellFrame
    abstract Pan: int * int * int * int * SceneState -> SceneState

/// Client-owned presentation. It cannot submit messages or change Runtime state.
type internal AvatarView
    (options: AvatarOptions, renderer: IAvatarRenderer, invalidate: unit -> unit, ?measurements: FrameMeasurements) =
    let clock = AnimationClock()
    let mutable scene = Scene.initial
    let inputs = RenderInputs(scene, clock.Snapshot, 0, 0)

    let coordinator =
        new FrameCoordinator(
            inputs.Capture,
            (fun request token -> renderer.Render(request, token)),
            invalidate,
            invalidate,
            options.RenderFps
        )

    let mutable image: TerminalFrame.Image option = None
    let mutable columns, rows = 0, 0
    let mutable observedItems: Map<string, ClientItem> option = None
    let mutable assistantStreaming = false
    let mutable paused = false
    let mutable help = false
    let mutable reported = false
    let mutable lastChoreography = ""
    let fpsWindow = Stopwatch.StartNew()
    let mutable lastSequence = 0L
    let mutable renderFps, renderMs = 0, 0.

    let publish () =
        if inputs.Publish(scene, clock.Snapshot, columns, rows) then
            coordinator.Wake()

    let change update =
        scene <- update scene
        publish ()
        invalidate ()

    let action value =
        change (fun state ->
            { state with
                Action = value
                ActionStart = clock.Time })

    let composition () =
        change (fun state ->
            { state with
                Composition =
                    if state.Composition = Composition.UpperBody then
                        Composition.Close
                    else
                        Composition.UpperBody
                Zoom = 1.f
                Pan = Vector3.Zero
                Pitch = 0.f })

    let expression () =
        change (fun state ->
            { state with
                Expression =
                    match state.Expression with
                    | Expression.Neutral -> Expression.Happy
                    | Expression.Happy -> Expression.Surprise
                    | Expression.Surprise -> Expression.Shy
                    | Expression.Shy -> Expression.Neutral })

    let pause () =
        paused <- not paused
        clock.Paused <- paused || rows < 6 || columns < 20
        publish ()
        invalidate ()

    let toggleHelp () =
        help <- not help
        invalidate ()

    let pan dx dy () =
        change (fun state -> renderer.Pan(columns, rows, dx, dy, state))

    let shortcuts =
        [ "F1", composition
          "F2", (fun () -> change Scene.fullView)
          "F3", (fun () -> action Galatea.Avatar.Action.Wave)
          "F4", expression
          "F5",
          (fun () ->
              action (
                  if scene.Action = Galatea.Avatar.Action.Dance then
                      Galatea.Avatar.Action.Idle
                  else
                      Galatea.Avatar.Action.Dance
              ))
          "F6", (fun () -> change (fun state -> { state with Light = 1 - state.Light }))
          "F7", pause
          "F8", (fun () -> change Scene.resetView)
          "F9", toggleHelp ]

    static member Height(width, height, conversationRows) =
        let available = height - conversationRows
        if width < 60 || available < 13 then 0 else available

    member _.Start() = coordinator.Start()
    member _.Options = options
    member _.Failed = coordinator.Failure.IsSome
    member _.Choreography = lastChoreography

    /// Client preferences and focused editor bindings take precedence over avatar shortcuts.
    member _.BindShortcuts(bindings: Bindings, reserved: Set<KeyPress>) =
        for chord, callback in shortcuts do
            match KeyChord.tryParse chord with
            | Some press when not (reserved.Contains press) && (bindings.TryFind press).IsNone ->
                bindings.Bind(press, callback)
            | _ -> ()

    member _.Publish(width, height, snapshot: ClientSnapshot) =
        let items = (ClientState.conversation snapshot).items

        if
            not (
                observedItems
                |> Option.exists (fun previous -> obj.ReferenceEquals(previous, items))
            )
        then
            observedItems <- Some items

            assistantStreaming <-
                items
                |> Map.exists (fun _ item -> item.kind = ItemKind.Assistant && item.state = ItemState.Streaming)

        let sessionOpt =
            (ClientState.conversation snapshot).session
            |> Option.bind snapshot.sessions.TryFind

        let hasQuestion = sessionOpt |> Option.bind _.question |> Option.isSome

        let hasFailure =
            sessionOpt |> Option.exists (fun s -> s.state = SessionRunState.Failed)

        let activityDesc = ClientChrome.activity snapshot |> Option.map snd

        let choreography =
            if hasFailure then
                "Failed"
            elif hasQuestion then
                "Question"
            elif assistantStreaming then
                "Streaming"
            elif
                activityDesc
                |> Option.exists (fun desc -> desc.StartsWith("Running ", StringComparison.Ordinal))
            then
                "Tool"
            elif activityDesc.IsSome then
                "Thinking"
            else
                "Idle"

        let choreographed =
            if choreography <> lastChoreography then
                lastChoreography <- choreography

                match choreography with
                | "Failed" -> Some(Expression.Surprise, Vector2(-0.12f, -0.18f), None)
                | "Question" -> Some(Expression.Happy, Vector2(0.0f, 0.14f), Some Galatea.Avatar.Action.Nod)
                | "Streaming" -> Some(Expression.Happy, Vector2(0.0f, 0.08f), None)
                | "Tool" -> Some(Expression.Neutral, Vector2(0.18f, -0.06f), None)
                | "Thinking" -> Some(Expression.Shy, Vector2(-0.15f, 0.12f), None)
                | _ -> Some(Expression.Neutral, Vector2.Zero, None)
            else
                None

        columns <- width
        rows <- height
        clock.Paused <- paused || rows < 6 || columns < 20

        scene <-
            match choreographed with
            | Some(expression, gaze, actionOpt) ->
                { scene with
                    SpeakingUntil = if assistantStreaming then Double.MaxValue else 0.
                    Expression = expression
                    Gaze = gaze
                    Action = defaultArg actionOpt scene.Action
                    ActionStart = if actionOpt.IsSome then clock.Time else scene.ActionStart }
            | None ->
                { scene with
                    SpeakingUntil = if assistantStreaming then Double.MaxValue else 0. }

        publish ()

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

    member _.RenderStage(width: int, height: int, ?palette: TerminalPalette) =
        let displayed =
            image
            |> Option.filter (fun frame -> frame.Width = width && frame.Height = height)

        let state = inputs.Capture().State

        let muted =
            palette
            |> Option.map _.Muted
            |> Option.filter ((<>) Color.Default)
            |> Option.defaultValue (Rgb(144uy, 164uy, 184uy))

        let accent =
            palette
            |> Option.map _.Accent
            |> Option.filter ((<>) Color.Default)
            |> Option.defaultValue (Rgb(99uy, 224uy, 200uy))

        let background =
            palette
            |> Option.map _.RecessedWell
            |> Option.filter ((<>) Color.Default)
            |> Option.defaultValue (Rgb(7uy, 12uy, 19uy))

        Ui.canvas
            { Measure = fun _ -> height
              Focusable = true
              Draw =
                fun painter ->
                    match displayed with
                    | Some frame -> frame.Draw painter
                    | None -> painter.FillAll(Style.Default |> Style.withBackground background)

                    let label x y text color =
                        if y >= 0 && y < painter.Height && x >= 0 && x < painter.Width then
                            let bg =
                                displayed
                                |> Option.map (fun frame ->
                                    frame.Background(
                                        Math.Clamp(x, 0, frame.Width - 1),
                                        Math.Clamp(y, 0, frame.Height - 1)
                                    ))
                                |> Option.defaultValue background

                            painter.Write(x, y, text, Style.foreground color |> Style.withBackground bg)
                            |> ignore

                    if help then
                        let statusText =
                            if displayed.IsNone then
                                if image.IsNone then
                                    "Loading avatar..."
                                else
                                    "Resizing avatar..."
                            elif paused then
                                "PAUSED / F7 Resume"
                            else
                                "LIVE 3D / F9 Help"

                        let lines =
                            [| "F1 Portrait/close  F2 Full  F3 Wave"
                               "F4 Expression  F5 Dance  F6 Tint"
                               "F7 Pause  F8 Reset  F9 Help"
                               "Drag: orbit | Right drag: pan | Wheel: zoom"
                               "Focus avatar: Tab framing, Ctrl+arrows camera"
                               "Alt+arrows pan; Enter/Esc returns to composer"
                               "Client shortcuts take precedence."
                               "Lighting: " + string<AvatarLighting> options.Lighting
                               "Renderer: " + renderer.Description
                               "FPS counts rendered frames, not screen refresh." |]

                        if height < 18 then
                            label 2 0 "GALATEA / AVATAR" accent
                            label (max 22 (width - 35)) 0 (sprintf "GPU %d fps / %.1f ms" renderFps renderMs) muted

                            label
                                2
                                1
                                (sprintf
                                    "%A / %.0f%% · %A / %A · %s"
                                    state.Composition
                                    (state.Zoom * 100.f)
                                    state.Action
                                    state.Expression
                                    statusText)
                                muted

                            for index in 0 .. min (lines.Length - 1) (max -1 (height - 3)) do
                                label 2 (2 + index) lines[index] muted
                        else
                            label 2 1 "GALATEA / AVATAR" accent
                            label (max 22 (width - 35)) 1 (sprintf "GPU %d fps / %.1f ms" renderFps renderMs) muted
                            label 2 2 (sprintf "%A / %.0f%%" state.Composition (state.Zoom * 100.f)) muted
                            label 2 3 (sprintf "%A / %A" state.Action state.Expression) muted
                            label 2 4 statusText muted

                            for index in 0 .. min (lines.Length - 1) (height - 7) do
                                label 2 (6 + index) lines[index] muted
                    elif displayed.IsNone then
                        label
                            2
                            (max 0 (height - 2))
                            (if image.IsNone then
                                 "Loading avatar..."
                             else
                                 "Resizing avatar...")
                            muted
                    elif paused then
                        label 2 (max 0 (height - 2)) "PAUSED · F7" muted }
        |> Ui.key "avatar-stage"
        |> Ui.fixedWidth (max 1 width)
        |> Ui.fixedHeight (max 1 height)
        |> Ui.bind (fun bindings ->
            bindings.Bind(KeyPress.Of Key.Tab, composition)
            bindings.Bind(KeyPress.Of Key.Enter, fun () -> bindings.Focus.Focus ComposerControl.Editor.key)
            bindings.Bind(KeyPress.Of Key.Escape, fun () -> bindings.Focus.Focus ComposerControl.Editor.key)
            bindings.Bind("Ctrl+Left", fun () -> change (CameraInput.orbit (-0.15f / max 1.f scene.Zoom) 0.f))
            bindings.Bind("Ctrl+Right", fun () -> change (CameraInput.orbit (0.15f / max 1.f scene.Zoom) 0.f))
            bindings.Bind("Ctrl+Up", fun () -> change (CameraInput.zoom 1.f))
            bindings.Bind("Ctrl+Down", fun () -> change (CameraInput.zoom -1.f))
            bindings.Bind("Alt+Left", pan -6 0)
            bindings.Bind("Alt+Right", pan 6 0)
            bindings.Bind("Alt+Up", pan 0 -3)
            bindings.Bind("Alt+Down", pan 0 3)
            bindings.Wheel <- Some(fun delta _ -> change (CameraInput.zoom (-float32 delta / 3.f)))
            bindings.DoubleClick <- Some(fun _ -> change Scene.resetView)

            bindings.Click <-
                Some(fun args ->
                    match displayed with
                    | Some frame when
                        args.LocalColumn >= 0
                        && args.LocalColumn < frame.Width
                        && args.LocalRow >= 0
                        && args.LocalRow < frame.Height
                        ->
                        let struct (material, worldY) = frame.Hit(args.LocalColumn, args.LocalRow)

                        if material >= 0 then
                            change (fun state ->
                                { state with
                                    Gaze =
                                        Vector2(
                                            Math.Clamp(
                                                float32 args.LocalColumn / float32 frame.Width * 2.f - 1.f,
                                                -1.f,
                                                1.f
                                            ),
                                            Math.Clamp(
                                                1.f - float32 args.LocalRow / float32 frame.Height * 2.f,
                                                -1.f,
                                                1.f
                                            )
                                        )
                                    Action =
                                        if worldY > renderer.ModelHeight * 0.8f then
                                            Galatea.Avatar.Action.Nod
                                        else
                                            Galatea.Avatar.Action.Wave
                                    ActionStart = clock.Time
                                    Expression =
                                        if worldY > renderer.ModelHeight * 0.8f then
                                            Expression.Happy
                                        else
                                            state.Expression })
                    | _ -> ())

            let drag panning (start: MouseArgs) =
                let mutable prior = start

                Some
                    { Move =
                        fun next ->
                            if
                                prior.Bounds.Width = next.Bounds.Width
                                && prior.Bounds.Height = next.Bounds.Height
                            then
                                let dx, dy = next.Column - prior.Column, next.Row - prior.Row

                                if panning then
                                    change (fun state ->
                                        renderer.Pan(next.Bounds.Width, next.Bounds.Height, dx, dy, state))
                                else
                                    change (CameraInput.drag next.Bounds.Height dx dy)

                            prior <- next
                      Finish = ignore }

            bindings.Drag <- Some(drag false)
            bindings.RightDrag <- Some(drag true))

    member this.Element(height: int) = this.RenderStage(columns, height)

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
        let renderer = new WorkerRenderer(options)

        let adapter =
            { new IAvatarRenderer with
                member _.Description = renderer.Description
                member _.ModelHeight = renderer.ModelHeight

                member _.Render(request, token) = renderer.Render(request, token)

                member _.Pan(width, height, dx, dy, state) =
                    renderer.Pan(width, height, dx, dy, state)

                member _.Dispose() = (renderer :> IDisposable).Dispose() }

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
