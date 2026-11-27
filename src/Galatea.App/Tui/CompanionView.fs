namespace Galatea.Tui

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Avatar
open Galatea.Terminal

/// The UI loop owns discovery, director state, and all renderer access.
type internal CompanionView
    (companionsDirectory: string option, invalidate: unit -> unit, ?inactivitySleepSeconds: float) =
    let renderer = new CompanionRenderer()
    let clock = AnimationClock()
    let sleepSeconds = defaultArg inactivitySleepSeconds 30.
    let mutable packs = []
    let mutable errors = []
    let mutable tracker = AvatarDirectorBridge.initial
    let mutable director = AvatarDirector.initial
    let mutable output: DirectorOutput option = None
    let mutable selected: CompanionPack option = None
    let mutable options = CompanionOptions.defaults
    let mutable columns, rows = 0, 0
    let mutable cellWidth, cellHeight = 8, 16
    let mutable scrims: GraphicsScrim list = []
    let mutable image: TerminalFrame.Image option = None
    let mutable clickRevision = 0
    let mutable lastActive = 0.
    let mutable wakeup: CancellationTokenSource option = None
    let mutable disposed = false
    let wakeupGate = obj ()
    let mutable faulted = Set.empty
    let mutable notice: string option = None

    let cancelWakeup () =
        lock wakeupGate (fun () ->
            wakeup
            |> Option.iter (fun source ->
                source.Cancel()
                source.Dispose())

            wakeup <- None)

    let reload () =
        let discovered, problems =
            companionsDirectory
            |> Option.map CompanionCatalog.discover
            |> Option.defaultValue ([], [])

        packs <- discovered
        errors <- problems
        image <- None

    do reload ()

    let schedule (input: DirectorInput) (value: DirectorOutput) mode =
        cancelWakeup ()

        if not clock.Paused then
            let now = input.NowSeconds

            let transitionDuration =
                match value.Transition with
                | TransitionCurve.FaceDissolve duration -> duration
                | TransitionCurve.KineticBounce
                | TransitionCurve.KineticTremble ->
                    if mode = AvatarRenderMode.Graphics || mode = AvatarRenderMode.Sixel then
                        0.15
                    else
                        0.
                | TransitionCurve.KineticSink ->
                    if mode = AvatarRenderMode.Graphics || mode = AvatarRenderMode.Sixel then
                        0.18
                    else
                        0.
                | TransitionCurve.KineticSettle ->
                    if mode = AvatarRenderMode.Graphics || mode = AvatarRenderMode.Sixel then
                        0.11
                    else
                        0.
                | TransitionCurve.SnappyCut -> 0.

            let deadlines =
                [ if now < value.TransitionStartedAt + transitionDuration then
                      yield min (now + 0.04) (value.TransitionStartedAt + transitionDuration)
                  if value.Pose <> PoseSlot.Doze && not value.DeepConcentration then
                      let cycle = floor (now / 4.2)

                      for offset in [ 0.25; 0.30; 0.41; 0.46; 3.8; 3.85; 3.96; 4.01; 4.2 ] do
                          if (offset >= 3.8 || int64 cycle % 4L = 3L) && cycle * 4.2 + offset > now + 0.001 then
                              yield cycle * 4.2 + offset
                  yield! AvatarDirector.nextWakeup input director |> Option.toList ]

            match
                deadlines
                |> List.filter (fun deadline -> deadline > now + 0.001)
                |> List.sort
                |> List.tryHead
            with
            | None -> ()
            | Some deadline ->
                let source = new CancellationTokenSource()
                let token = source.Token
                wakeup <- Some source

                task {
                    try
                        do! Task.Delay(TimeSpan.FromSeconds(max 0.001 (deadline - now)), token)

                        lock wakeupGate (fun () ->
                            if not token.IsCancellationRequested then
                                invalidate ())
                    with :? OperationCanceledException when token.IsCancellationRequested ->
                        ()
                }
                |> ignore

    member _.BeforeFrame() =
        let pending = notice
        notice <- None
        pending

    member _.Packs = packs
    member _.DiscoveryErrors = errors
    member _.Output = output
    member _.CacheHits = renderer.CacheHits
    member _.CacheMisses = renderer.CacheMisses

    member _.WakeupScheduled =
        wakeup |> Option.exists (fun source -> not source.IsCancellationRequested)

    member _.Suspend() =
        cancelWakeup ()
        clock.Paused <- true
        image <- None

    member _.ReloadPacks() =
        reload ()
        invalidate ()

    member _.Resolve(snapshot: ClientSnapshot) =
        let model, provider = AvatarDirectorBridge.activeCharacterHint snapshot

        CompanionCatalog.resolve snapshot.preferences.companion.Mode model provider (Some "deepseek") packs
        |> Option.filter (fun pack -> not (faulted.Contains(pack.Id, pack.AssetRevision)))

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let width, height = capabilities.CellPixels |> Option.defaultValue (8, 16)
        cellWidth <- Math.Clamp(width, 1, 128)
        cellHeight <- Math.Clamp(height, 1, 255)

    member _.NotifyUserActivity() = lastActive <- clock.Time

    member this.Publish(width, height, avatar: AvatarInteraction, snapshot: ClientSnapshot) =
        if columns <> width || rows <> height then
            scrims <- []

        columns <- width
        rows <- height
        options <- snapshot.preferences.companion

        if tracker.Surface <> Some snapshot.active then
            tracker <- AvatarDirectorBridge.initial
            director <- AvatarDirector.initial
            output <- None
            image <- None
            clickRevision <- 0
            lastActive <- clock.Time

        selected <-
            if snapshot.preferences.avatar.IsSome then
                None
            else
                this.Resolve snapshot

        if selected.IsNone || not (CompanionRenderer.shouldRender columns rows) then
            cancelWakeup ()
            image <- None
            clock.Paused <- true
        else
            clock.Paused <- avatar.paused || not snapshot.windowFocused
            let now = clock.Time

            let input, nextTracker =
                AvatarDirectorBridge.observe now clickRevision (max 0. (now - lastActive)) sleepSeconds snapshot tracker

            let active =
                input.IsThinking
                || input.IsRunningTool
                || input.IsStreaming
                || input.HasQuestion
                || input.HasSetupPrompt
                || input.IsTypingComposer
                || input.IsBrowsingPanel

            if active then
                lastActive <- now

            let input =
                { input with
                    InactivitySeconds = if active then 0. else input.InactivitySeconds }

            let input =
                if avatar.uiHidden then
                    { input with
                        IsTypingComposer = false
                        IsBrowsingPanel = false }
                else
                    input

            let value, next = AvatarDirectorBridge.step input tracker nextTracker director
            tracker <- nextTracker
            director <- next
            output <- Some value
            schedule input value avatar.mode

    member _.PublishScrims(width, height, drawnScrims) =
        if width = columns && height = rows && scrims <> drawnScrims then
            scrims <- drawnScrims
            invalidate ()

    member _.Poke(column, row) =
        match image with
        | Some frame when let struct (material, _) = frame.Hit(column, row) in material >= 0 ->
            clickRevision <- clickRevision + 1
            lastActive <- clock.Time
            invalidate ()
            true
        | _ -> false

    member _.RenderBackdrop
        (width, height, avatar: AvatarInteraction, dispatch: ClientAction -> unit, palette: TerminalPalette)
        =
        match selected, output with
        | Some pack, Some value when width = columns && height = rows && CompanionRenderer.shouldRender width height ->
            let motion = AvatarDirector.evaluateMotion clock.Time avatar.mode value

            let backdrop =
                match palette.RecessedWell with
                | Rgb(r, g, b) -> struct (r, g, b)
                | _ -> struct (7uy, 11uy, 16uy)

            let rendered =
                try
                    renderer.Render
                        { Pack = pack
                          Pose = value.Pose
                          FaceKey = value.FaceKey
                          PreviousFaceKey = motion.PreviousFaceKey
                          DissolveProgress = motion.DissolveProgress
                          Emote = value.Emote
                          EmotesEnabled = options.Emotes
                          OffsetX = motion.OffsetX
                          OffsetY = motion.OffsetY
                          Columns = width
                          Rows = height
                          CellPixelWidth = cellWidth
                          CellPixelHeight = cellHeight
                          Mode = avatar.mode
                          BackdropColor = backdrop
                          Scrims =
                            if avatar.mode = AvatarRenderMode.Graphics || avatar.mode = AvatarRenderMode.Sixel then
                                scrims
                            else
                                [] }
                    |> Some
                with (:? InvalidDataException | :? IOException | :? UnauthorizedAccessException) as error ->
                    faulted <- faulted.Add(pack.Id, pack.AssetRevision)
                    selected <- None
                    image <- None
                    cancelWakeup ()
                    clock.Paused <- true
                    notice <- Some($"Companion disabled (%s{pack.Id}): %s{error.Message}")
                    invalidate ()
                    None

            rendered
            |> Option.map (fun frame ->
                image <- Some frame
                let act action = dispatch (ClientAction.Avatar action)

                Ui.canvas
                    { Measure = fun _ -> height
                      Focusable = avatar.uiHidden
                      Draw = fun painter -> frame.Draw(painter, enableGraphics = frame.GraphicsPayload.IsSome) }
                |> Ui.key AvatarControl.Stage.key
                |> Ui.inRegion FocusRegion.Avatar
                |> Ui.fill
                |> Ui.bind (fun bindings ->
                    if avatar.uiHidden then
                        bindings.Bind(KeyPress.Of Key.Space, fun () -> act AvatarAction.TogglePause)
                        bindings.Bind(KeyPress.Of Key.Enter, fun () -> act (AvatarAction.SetUiHidden false))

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

                    bindings.Click <-
                        Some(fun args ->
                            let struct (material, _) = frame.Hit(args.LocalColumn, args.LocalRow)

                            if material >= 0 then
                                clickRevision <- clickRevision + 1
                                lastActive <- clock.Time
                                invalidate ())))
        | _ -> None

    member _.RenderDiagnostics(avatar: AvatarInteraction, palette: TerminalPalette) =
        match selected, output with
        | Some pack, Some value when avatar.diagnostics && not avatar.uiHidden ->
            [ sprintf "GALATEA / COMPANION · %s" pack.Id
              sprintf "%A / %A / %A" value.Pose value.Emotion value.Gaze
              sprintf "%A · cache %d hits / %d misses" avatar.mode renderer.CacheHits renderer.CacheMisses ]
            |> List.map (fun line -> [ Ui.span line (TerminalTheme.foreground palette.Muted) ])
            |> Ui.spans Ellipsis
            |> Ui.fixedWidth 60
            |> Ui.fixedHeight 3
            |> Ui.frostedScrim palette.Scrim 0.76
            |> Ui.placed 2 1
            |> Some
        | _ -> None

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                cancelWakeup ()
                (renderer :> IDisposable).Dispose()
