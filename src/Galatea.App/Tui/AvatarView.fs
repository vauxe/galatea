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
    let mutable stageMode = options.Layout
    let mutable fullComposerOpen = false

    let mutable preferredGraphicsMode =
        match options.Graphics with
        | AvatarGraphics.Sixel -> AvatarRenderMode.Sixel
        | _ -> AvatarRenderMode.Graphics

    let initialMode =
        match options.Graphics with
        | AvatarGraphics.Sixel -> AvatarRenderMode.Sixel
        | AvatarGraphics.Kitty -> AvatarRenderMode.Graphics
        | AvatarGraphics.Auto
        | AvatarGraphics.Off ->
            if options.Glyphs = AvatarGlyphMode.Braille then
                AvatarRenderMode.Braille
            else
                AvatarRenderMode.Full

    let mutable scene =
        { Scene.initial with
            Mode = initialMode }

    let mutable cellPixelWidth, cellPixelHeight = 8, 16

    let inputs =
        RenderInputs(scene, clock.Snapshot, 0, 0, cellPixelWidth, cellPixelHeight)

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
    let mutable lastChoreography: ChoreographyState option = None
    let mutable lastCoReading = false
    let fpsWindow = Stopwatch.StartNew()
    let mutable lastSequence = 0L
    let mutable renderFps, renderMs = 0, 0.

    let publish () =
        if inputs.Publish(scene, clock.Snapshot, columns, rows, cellPixelWidth, cellPixelHeight) then
            coordinator.Wake()

    let change update =
        scene <- update scene
        publish ()
        invalidate ()

    let composition () =
        change (fun state ->
            { state with
                Composition =
                    match state.Composition with
                    | Composition.UpperBody -> Composition.Close
                    | Composition.Close -> Composition.Full
                    | Composition.Full -> Composition.UpperBody
                Zoom = 1.f
                Pan = Vector3.Zero
                Pitch = 0.f })

    let pause () =
        paused <- not paused
        clock.Paused <- paused || rows < 6 || columns < 20
        publish ()
        invalidate ()

    let toggleHelp () =
        help <- not help
        invalidate ()

    let cycleMode () =
        change (fun state ->
            { state with
                Mode =
                    match state.Mode with
                    | AvatarRenderMode.Full -> AvatarRenderMode.Braille
                    | AvatarRenderMode.Braille -> preferredGraphicsMode
                    | AvatarRenderMode.Graphics
                    | AvatarRenderMode.Sixel -> AvatarRenderMode.Full })

    let cycleStage () =
        fullComposerOpen <- false

        stageMode <-
            match stageMode with
            | AvatarStageMode.Split -> AvatarStageMode.Cinema
            | AvatarStageMode.Cinema -> AvatarStageMode.Full
            | AvatarStageMode.Full -> AvatarStageMode.Split

        invalidate ()

    let pan dx dy () =
        change (fun state -> renderer.Pan(columns, rows, dx, dy, state))

    static member Height(width, height, conversationRows) =
        let available = height - conversationRows
        if width < 60 || available < 13 then 0 else available

    /// Reserves one bottom row for the visible stage control strip when the stage is large enough.
    static member CanvasHeight(width, height) =
        if width >= 28 && height >= 7 then height - 1 else height

    member _.Start() = coordinator.Start()
    member _.Options = options
    member _.StageMode = stageMode
    member _.FullComposerOpen = fullComposerOpen
    member _.Failed = coordinator.Failure.IsSome

    member _.Choreography = lastChoreography |> Option.map _.name |> Option.defaultValue ""

    member _.CycleStage() = cycleStage ()
    member _.CycleMode() = cycleMode ()
    member _.ToggleHelp() = toggleHelp ()
    member _.ResetView() = change Scene.resetView

    member _.OpenFullComposer() =
        if not fullComposerOpen then
            fullComposerOpen <- true
            invalidate ()

    member _.CloseFullComposer() =
        if fullComposerOpen then
            fullComposerOpen <- false
            invalidate ()

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let cw, ch = capabilities.CellPixels |> Option.defaultValue (8, 16)
        cellPixelWidth <- Math.Clamp(cw, 1, 128)
        cellPixelHeight <- Math.Clamp(ch, 1, 255)

        preferredGraphicsMode <-
            match options.Graphics with
            | AvatarGraphics.Kitty -> AvatarRenderMode.Graphics
            | AvatarGraphics.Sixel -> AvatarRenderMode.Sixel
            | AvatarGraphics.Auto
            | AvatarGraphics.Off ->
                if capabilities.Sixel && not capabilities.KittyGraphics then
                    AvatarRenderMode.Sixel
                else
                    AvatarRenderMode.Graphics

        if options.Graphics = AvatarGraphics.Auto then
            let autoTarget =
                if capabilities.KittyGraphics then
                    AvatarRenderMode.Graphics
                elif capabilities.Sixel then
                    AvatarRenderMode.Sixel
                elif options.Glyphs = AvatarGlyphMode.Braille then
                    AvatarRenderMode.Braille
                else
                    AvatarRenderMode.Full

            if scene.Mode <> autoTarget then
                scene <- { scene with Mode = autoTarget }

        publish ()

    member _.Publish(width, height, snapshot: ClientSnapshot, ?coReading: bool) =
        let isCoReading = defaultArg coReading false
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

        let choreographyState =
            OscilloscopeView.choreographyWithStreaming (Some assistantStreaming) snapshot

        let choreographed =
            if lastChoreography <> Some choreographyState || isCoReading <> lastCoReading then
                lastChoreography <- Some choreographyState
                lastCoReading <- isCoReading

                let expr, baseGaze, actionOpt =
                    match choreographyState with
                    | ChoreographyState.Failed -> Expression.Surprise, Vector2(-0.12f, -0.18f), None
                    | ChoreographyState.Question ->
                        Expression.Happy, Vector2(0.0f, 0.14f), Some Galatea.Avatar.Action.Nod
                    | ChoreographyState.Streaming -> Expression.Happy, Vector2(0.0f, 0.08f), None
                    | ChoreographyState.Tool -> Expression.Neutral, Vector2(0.18f, -0.06f), None
                    | ChoreographyState.Thinking -> Expression.Shy, Vector2(-0.15f, 0.12f), None
                    | ChoreographyState.Idle -> Expression.Neutral, Vector2.Zero, None

                let adjustedGaze =
                    if isCoReading then
                        Vector2(Math.Clamp(baseGaze.X + 0.30f, -1.f, 1.f), baseGaze.Y)
                    else
                        baseGaze

                Some(expr, adjustedGaze, actionOpt)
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

    member _.RenderStage
        (
            width: int,
            height: int,
            ?palette: TerminalPalette,
            ?isFullStage: bool,
            ?fullStageSubtitle: string * bool,
            ?onFocusComposer: unit -> unit,
            ?onTypeToChat: string -> unit,
            ?onPasteToChat: string -> unit
        ) =
        let isFullStage = defaultArg isFullStage false
        let showStrip = width >= 28 && height >= 7
        let canvasHeight = if showStrip then height - 1 else height

        let displayed =
            image
            |> Option.filter (fun frame -> frame.Width = width && frame.Height = canvasHeight)

        let state = inputs.Capture().State

        let foreground =
            palette
            |> Option.map _.Foreground
            |> Option.filter ((<>) Color.Default)
            |> Option.defaultValue (Rgb(226uy, 236uy, 245uy))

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
            |> Option.defaultValue (Rgb(7uy, 11uy, 16uy))

        let hairline =
            palette
            |> Option.map _.Hairline
            |> Option.filter ((<>) Color.Default)
            |> Option.defaultValue (Rgb(34uy, 52uy, 68uy))

        let stripControls () =
            let modeLabel =
                match state.Mode with
                | AvatarRenderMode.Full -> " Chars "
                | AvatarRenderMode.Braille -> " Braille "
                | AvatarRenderMode.Graphics
                | AvatarRenderMode.Sixel -> " Graphics "

            let stageLabel =
                match stageMode with
                | AvatarStageMode.Split -> " Split "
                | AvatarStageMode.Cinema -> " Cinema "
                | AvatarStageMode.Full -> " Full "

            let cameraMoved =
                abs (state.Zoom - 1.f) > 0.01f
                || state.Pan <> Vector3.Zero
                || abs state.Yaw > 0.01f
                || abs state.Pitch > 0.01f
                || state.Composition <> Composition.UpperBody

            let stageEnd = max 0 (width - 1)
            let stageStart = max 0 (stageEnd - stageLabel.Length)
            let modeEnd = max 0 (stageStart - 1)
            let modeStart = max 0 (modeEnd - modeLabel.Length)

            let resetLabel = " Reset "

            let resetSpan =
                if cameraMoved && modeStart >= resetLabel.Length + 10 then
                    let rEnd = modeStart - 1
                    let rStart = rEnd - resetLabel.Length
                    ValueSome(struct (rStart, rEnd))
                else
                    ValueNone

            let leftLimit =
                match resetSpan with
                | ValueSome(struct (rStart, _)) -> max 0 (rStart - 1)
                | ValueNone -> max 0 (modeStart - 1)

            struct (modeLabel,
                    struct (modeStart, modeEnd),
                    stageLabel,
                    struct (stageStart, stageEnd),
                    resetSpan,
                    leftLimit)

        Ui.canvas
            { Measure = fun _ -> height
              Focusable = true
              Draw =
                fun painter ->
                    let expectedFormat =
                        if state.Mode = AvatarRenderMode.Sixel then
                            ValueSome GraphicsFormat.SixelDcs
                        elif state.Mode = AvatarRenderMode.Graphics then
                            ValueSome GraphicsFormat.KittyPng
                        else
                            ValueNone

                    let useGraphics =
                        not help
                        && not paused
                        && (match expectedFormat, displayed with
                            | ValueSome fmt, Some frame -> frame.GraphicsPayload.IsSome && frame.GraphicsFormat = fmt
                            | _ -> false)

                    painter.FillAll(Style.Default |> Style.withBackground background)

                    match displayed with
                    | Some frame -> frame.Draw(painter, enableGraphics = useGraphics)
                    | None -> ()

                    // Holographic plinth glow along the bottom edge of the 3D canvas when no strip is shown.
                    if
                        not showStrip
                        && not help
                        && not useGraphics
                        && canvasHeight >= 8
                        && painter.Width >= 14
                    then
                        let plinthLen = min 18 (max 8 (painter.Width / 2))
                        let plinthX = max 0 ((painter.Width - plinthLen) / 2)
                        let plinthY = canvasHeight - 1

                        let plinthBg =
                            displayed
                            |> Option.map (fun frame ->
                                frame.Background(
                                    Math.Clamp(plinthX, 0, frame.Width - 1),
                                    Math.Clamp(plinthY, 0, frame.Height - 1)
                                ))
                            |> Option.defaultValue background

                        let plinthRule = String.replicate plinthLen "─"

                        painter.Write(
                            plinthX,
                            plinthY,
                            plinthRule,
                            Style.foreground hairline
                            |> Style.withBackground plinthBg
                            |> Style.withAttributes TextAttributes.Dim
                        )
                        |> ignore

                    let label x y text color =
                        if y >= 0 && y < canvasHeight && x >= 0 && x < painter.Width then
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
                                "PAUSED · Space Resume"
                            else
                                "LIVE 3D"

                        let lines =
                            [| "Drag: orbit | Right-drag or Shift+drag: pan | Wheel: zoom"
                               "Click character: nod / wave | Double-click character: reset"
                               "Bottom bar buttons switch Chars/Braille/Graphics & Split/Cinema/Full"
                               "In Full mode, just start typing anywhere to message Galatea"
                               "Lighting: "
                               + string<AvatarLighting> options.Lighting
                               + " · Mode: "
                               + string<AvatarRenderMode> state.Mode
                               + " · Stage: "
                               + string<AvatarStageMode> stageMode
                               "Renderer: " + renderer.Description
                               "FPS counts rendered frames, not screen refresh." |]

                        if canvasHeight < 18 then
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

                            for index in 0 .. min (lines.Length - 1) (max -1 (canvasHeight - 3)) do
                                label 2 (2 + index) lines[index] muted
                        else
                            label 2 1 "GALATEA / AVATAR" accent
                            label (max 22 (width - 35)) 1 (sprintf "GPU %d fps / %.1f ms" renderFps renderMs) muted
                            label 2 2 (sprintf "%A / %.0f%%" state.Composition (state.Zoom * 100.f)) muted
                            label 2 3 (sprintf "%A / %A" state.Action state.Expression) muted
                            label 2 4 statusText muted

                            for index in 0 .. min (lines.Length - 1) (canvasHeight - 7) do
                                label 2 (6 + index) lines[index] muted
                    elif displayed.IsNone then
                        label
                            2
                            (max 0 (canvasHeight - 2))
                            (if image.IsNone then
                                 "Loading avatar..."
                             else
                                 "Resizing avatar...")
                            muted
                    elif paused then
                        label 2 (max 0 (canvasHeight - 2)) "PAUSED · Space" muted

                    // Visible 1-row stage control strip below the 3D pixel rectangle (never occluded by Sixel/Kitty).
                    if showStrip then
                        let stripY = height - 1

                        let struct (modeLabel, struct (modeStart, _), stageLabel, struct (stageStart, _), resetSpan,
                                    leftLimit) =
                            stripControls ()

                        let pillStyle = Style.foreground accent |> Style.withBackground hairline
                        let resetStyle = Style.foreground foreground |> Style.withBackground hairline

                        match resetSpan with
                        | ValueSome(struct (rStart, _)) ->
                            painter.Write(rStart, stripY, " Reset ", resetStyle) |> ignore
                        | ValueNone -> ()

                        if modeStart > 0 then
                            painter.Write(modeStart, stripY, modeLabel, pillStyle) |> ignore

                        if stageStart > 0 then
                            painter.Write(stageStart, stripY, stageLabel, pillStyle) |> ignore

                        let maxLeftCols = max 0 (leftLimit - 2)

                        if maxLeftCols >= 8 then
                            if isFullStage then
                                match fullStageSubtitle with
                                | Some(subText, isReply) when subText <> "" ->
                                    let prefix = if isReply then "◇ " else "◐ "
                                    let prefixStyle = Style.foreground accent |> Style.withBackground background

                                    let bodyStyle =
                                        Style.foreground (if isReply then foreground else muted)
                                        |> Style.withBackground background

                                    let x1 = painter.Write(1, stripY, prefix, prefixStyle)
                                    let bodyBudget = max 1 (leftLimit - x1 - 1)

                                    let clipped =
                                        if TextWidth.measure subText <= bodyBudget then
                                            subText
                                        else
                                            ClientChrome.abbreviateWithSymbols false bodyBudget subText

                                    let x2 = painter.Write(x1, stripY, clipped, bodyStyle)

                                    let replyHint = "  · Type to reply"

                                    if leftLimit - x2 >= replyHint.Length + 1 then
                                        painter.Write(
                                            x2,
                                            stripY,
                                            replyHint,
                                            Style.foreground muted
                                            |> Style.withBackground background
                                            |> Style.withAttributes TextAttributes.Dim
                                        )
                                        |> ignore
                                | _ ->
                                    let promptText =
                                        if maxLeftCols >= 44 then
                                            "› Type anywhere or click here to message Galatea…"
                                        else
                                            "› Type or click to chat…"

                                    painter.Write(
                                        1,
                                        stripY,
                                        ClientChrome.abbreviateWithSymbols false maxLeftCols promptText,
                                        Style.foreground muted |> Style.withBackground background
                                    )
                                    |> ignore
                            else
                                let hintText =
                                    if maxLeftCols >= 41 then
                                        "Drag orbit · Right-drag pan · Scroll zoom"
                                    elif maxLeftCols >= 24 then
                                        "Drag orbit · Scroll zoom"
                                    else
                                        "Drag · Scroll"

                                painter.Write(
                                    1,
                                    stripY,
                                    hintText,
                                    Style.foreground muted
                                    |> Style.withBackground background
                                    |> Style.withAttributes TextAttributes.Dim
                                )
                                |> ignore }
        |> Ui.key AvatarControl.Stage.key
        |> Ui.inRegion (FocusRegion.Other "avatar")
        |> Ui.fixedWidth (max 1 width)
        |> Ui.fixedHeight (max 1 height)
        |> Ui.bind (fun bindings ->
            let focusComposer () =
                onFocusComposer |> Option.iter (fun f -> f ())
                bindings.Focus.Focus ComposerControl.Editor.key

            let returnToComposer () =
                if stageMode = AvatarStageMode.Full then
                    stageMode <- AvatarStageMode.Split
                    fullComposerOpen <- false
                    invalidate ()

                focusComposer ()

            let activateChat initialText =
                match onTypeToChat with
                | Some sendToChat ->
                    sendToChat initialText
                    focusComposer ()
                | None -> returnToComposer ()

            let orbitYaw delta () =
                change (CameraInput.orbit (delta / max 1.f scene.Zoom) 0.f)

            let orbitPitch delta () =
                change (CameraInput.orbit 0.f (delta / max 1.f scene.Zoom))

            bindings.Bind(KeyPress.Of Key.Tab, composition)
            bindings.Bind(KeyPress.Of Key.Space, pause)

            bindings.Bind(KeyPress.Of Key.Enter, fun () -> if isFullStage then activateChat "" else focusComposer ())

            bindings.Bind(KeyPress.Of Key.Escape, returnToComposer)
            bindings.Bind(KeyPress.Of Key.Left, orbitYaw -0.15f)
            bindings.Bind(KeyPress.Of Key.Right, orbitYaw 0.15f)
            bindings.Bind(KeyPress.Of Key.Up, orbitPitch 0.10f)
            bindings.Bind(KeyPress.Of Key.Down, orbitPitch -0.10f)
            bindings.Bind("Shift+Left", pan -6 0)
            bindings.Bind("Shift+Right", pan 6 0)
            bindings.Bind("Shift+Up", pan 0 -3)
            bindings.Bind("Shift+Down", pan 0 3)

            bindings.Text <-
                Some(fun text ->
                    if isFullStage && onTypeToChat.IsSome then
                        activateChat text
                        true
                    elif text = "+" || text = "=" then
                        change (CameraInput.zoom 1.f)
                        true
                    elif text = "-" || text = "_" then
                        change (CameraInput.zoom -1.f)
                        true
                    elif onTypeToChat.IsSome && text.Length > 0 then
                        activateChat text
                        true
                    else
                        false)

            bindings.Paste <-
                Some(fun text ->
                    match onPasteToChat with
                    | Some pasteToChat when text.Length > 0 ->
                        pasteToChat text
                        focusComposer ()
                        true
                    | _ -> false)

            bindings.Wheel <- Some(fun delta _ -> change (CameraInput.zoom (-float32 delta / 3.f)))

            let handleStripClick (args: MouseArgs) =
                let struct (_, struct (modeStart, modeEnd), _, struct (stageStart, stageEnd), resetSpan, leftLimit) =
                    stripControls ()

                let x = args.LocalColumn

                let hitReset =
                    match resetSpan with
                    | ValueSome(struct (rStart, rEnd)) -> x >= rStart && x < rEnd
                    | ValueNone -> false

                if hitReset then
                    change Scene.resetView

                    if not isFullStage then
                        focusComposer ()
                elif x >= modeStart && x < modeEnd then
                    cycleMode ()

                    if not isFullStage then
                        focusComposer ()
                elif x >= stageStart && x < stageEnd then
                    cycleStage ()

                    if stageMode <> AvatarStageMode.Full then
                        focusComposer ()
                elif isFullStage && x >= 0 && x <= leftLimit then
                    activateChat ""

            bindings.DoubleClick <-
                Some(fun args ->
                    if showStrip && args.LocalRow = height - 1 then
                        handleStripClick args
                    elif args.ClickCount % 2 = 0 then
                        let hitsCharacter =
                            match displayed with
                            | Some frame when
                                args.LocalColumn >= 0
                                && args.LocalColumn < frame.Width
                                && args.LocalRow >= 0
                                && args.LocalRow < frame.Height
                                ->
                                let struct (material, _) = frame.Hit(args.LocalColumn, args.LocalRow)
                                material >= 0
                            | _ -> false

                        if hitsCharacter then
                            change Scene.resetView
                        else
                            cycleStage ()

                            if stageMode <> AvatarStageMode.Full then
                                focusComposer ())

            bindings.Click <-
                Some(fun args ->
                    if showStrip && args.LocalRow = height - 1 then
                        handleStripClick args
                    else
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

            let drag forcePan (start: MouseArgs) =
                if showStrip && start.LocalRow = height - 1 then
                    None
                else
                    let panning = forcePan || start.Modifiers.HasFlag Modifiers.Shift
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
