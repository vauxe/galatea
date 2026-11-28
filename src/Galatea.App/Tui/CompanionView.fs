namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Avatar
open Galatea.Terminal

/// The UI loop owns discovery, director state, and all renderer access.
type internal CompanionView
    (
        companionsDirectory: string option,
        invalidate: unit -> unit,
        ?inactivitySleepSeconds: float,
        ?glyphAtlas: Lazy<GlyphFitter.Template array>
    ) =
    let renderer =
        new CompanionRenderer(64, defaultArg glyphAtlas CompanionEncoder.packagedAtlas)

    let clock = AnimationClock()

    let sleepSeconds =
        defaultArg inactivitySleepSeconds AvatarDirector.defaultSleepSeconds

    let mutable packs = []
    let mutable errors = []
    let mutable tracker = AvatarDirectorBridge.initial
    let mutable director = AvatarDirector.initial
    let mutable output: DirectorOutput option = None
    let mutable selected: CompanionPack option = None
    let mutable options = CompanionOptions.defaults
    let mutable columns, rows = 0, 0
    let mutable cellWidth, cellHeight = 8, 16
    let mutable image: TerminalFrame.Image option = None
    let mutable clickRevision = 0
    let mutable lastActive = 0.
    let mutable activeUi = false
    let mutable wakeup: CancellationTokenSource option = None
    let mutable disposed = false
    let wakeupGate = obj ()
    let mutable faulted = Set.empty
    let mutable charsUnavailable = false
    let mutable notice: string option = None

    let supportsDisplay mode =
        mode <> CellDisplay.Chars || not charsUnavailable

    let canRender width height (avatar: AvatarInteraction) =
        match avatar.display with
        | StageDisplay.Companion mode ->
            selected.IsSome
            && supportsDisplay mode
            && CompanionRenderer.shouldRender width height
        | StageDisplay.Pmx _ -> false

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
        faulted <- Set.intersect faulted (discovered |> Seq.map (fun pack -> pack.Id, pack.AssetRevision) |> Set.ofSeq)
        errors <- problems
        image <- None

    do reload ()

    let schedule (input: DirectorInput) (value: DirectorOutput) =
        cancelWakeup ()

        let now = input.NowSeconds

        let transitionDuration =
            match value.Transition with
            | TransitionCurve.FaceDissolve duration -> duration
            | TransitionCurve.PoseCut _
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
            |> List.filter (fun deadline -> deadline > now)
            |> List.sort
            |> List.tryHead
        with
        | None -> ()
        | Some deadline ->
            let source = new CancellationTokenSource()
            let token = source.Token
            let timeline = clock.Snapshot
            wakeup <- Some source

            task {
                try
                    let remaining () =
                        deadline - timeline.At(Stopwatch.GetTimestamp())

                    // Re-arm only when the timer fires ahead of the monotonic deadline.
                    let mutable delay = remaining ()

                    while delay > 0. do
                        do! Task.Delay(TimeSpan.FromMilliseconds(ceil (delay * 1000.)), token)
                        delay <- remaining ()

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
        columns <- width
        rows <- height
        options <- snapshot.preferences.companion

        selected <-
            if snapshot.preferences.avatar.IsSome then
                None
            else
                this.Resolve snapshot

        let now = clock.Time

        if tracker.Surface.IsNone then
            lastActive <- now

        let observation, nextTracker =
            AvatarDirectorBridge.observe now clickRevision (now - lastActive) sleepSeconds snapshot tracker

        if tracker.Surface <> nextTracker.Surface || tracker.Session <> nextTracker.Session then
            clickRevision <- 0
            image <- None

        let active = AvatarDirector.isActive observation

        if active || activeUi then
            lastActive <- now

        activeUi <- active

        let input =
            { observation with
                ClickRevision = clickRevision
                InactivitySeconds = now - lastActive }

        let value, next = AvatarDirectorBridge.step input tracker nextTracker director
        tracker <- nextTracker
        director <- next
        output <- Some value

        if canRender width height avatar then
            schedule input value
        else
            cancelWakeup ()
            image <- None

    member _.Poke(column, row) =
        match image with
        | Some frame when let struct (material, _) = frame.Hit(column, row) in material >= 0 ->
            clickRevision <- clickRevision + 1
            lastActive <- clock.Time
            invalidate ()
            true
        | _ -> false

    member _.NextDisplay(mode: CellDisplay) =
        if supportsDisplay mode.Next then
            mode.Next
        else
            mode.Next.Next

    member _.CanRenderBackdrop(width, height, avatar) = canRender width height avatar

    member this.RenderBackdrop
        (width, height, avatar: AvatarInteraction, dispatch: ClientAction -> unit, palette: TerminalPalette)
        =
        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when
            width = columns && height = rows && canRender width height avatar
            ->
            let progress, previousFace = AvatarDirector.faceDissolve clock.Time value

            let struct (backdrop, foreground) = TerminalTheme.stageColors palette

            let rendered =
                try
                    renderer.Render
                        { Pack = pack
                          Pose = value.Pose
                          FaceKey = value.FaceKey
                          PreviousFaceKey = previousFace
                          DissolveProgress = progress
                          Emote = value.Emote
                          EmotesEnabled = options.Emotes
                          Columns = width
                          Rows = height
                          CellPixelWidth = cellWidth
                          CellPixelHeight = cellHeight
                          Mode = mode
                          Color = avatar.color
                          BackdropColor = backdrop
                          ForegroundColor = foreground }
                    |> Some
                with
                | CompanionAtlasUnavailable message ->
                    image <- None

                    charsUnavailable <- true
                    cancelWakeup ()
                    notice <- Some message
                    invalidate ()
                    None
                | (:? InvalidDataException | :? IOException | :? UnauthorizedAccessException) as error ->
                    faulted <- faulted.Add(pack.Id, pack.AssetRevision)
                    selected <- None
                    image <- None
                    cancelWakeup ()
                    notice <- Some($"Companion disabled (%s{pack.Id}): %s{error.Message}")
                    invalidate ()
                    None

            rendered
            |> Option.map (fun frame ->
                image <- Some frame

                Ui.canvas
                    { Measure = fun _ -> height
                      Focusable = avatar.uiHidden
                      Draw = fun painter -> frame.Draw(painter, enableGraphics = false) }
                |> Ui.noSelect
                |> Ui.key AvatarControl.Stage.key
                |> Ui.inRegion FocusRegion.Avatar
                |> Ui.fill
                |> Ui.bind (fun bindings ->
                    if avatar.uiHidden then
                        TerminalKeys.configureStage
                            bindings
                            (fun () ->
                                dispatch (
                                    ClientAction.EditStagePreferences(
                                        StagePreferenceEdit.SetCompanionDisplay(this.NextDisplay mode)
                                    )
                                ))
                            (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                            None

                    bindings.Click <-
                        Some(fun args ->
                            let struct (material, _) = frame.Hit(args.LocalColumn, args.LocalRow)

                            if material >= 0 then
                                clickRevision <- clickRevision + 1
                                lastActive <- clock.Time
                                invalidate ()
                            elif not avatar.uiHidden then
                                dispatch (ClientAction.FocusRegion FocusRegion.Composer))))
        | _ ->
            image <- None
            None

    member _.RenderDiagnostics(avatar: AvatarInteraction, palette: TerminalPalette) =
        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when avatar.diagnostics && not avatar.uiHidden ->
            [ sprintf "GALATEA / COMPANION · %s" pack.Id
              sprintf "%A / %A / %A" value.Pose value.Emotion value.Gaze
              sprintf "%A · cache %d hits / %d misses" mode renderer.CacheHits renderer.CacheMisses ]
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
