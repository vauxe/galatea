namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Avatar
open Galatea.Terminal

/// The UI owns acting state; the worker exclusively owns bitmap and frame caches.
type internal CompanionView
    (
        companionsDirectory: string option,
        invalidate: unit -> unit,
        ?inactivitySleepSeconds: float,
        ?glyphAtlas: Lazy<GlyphFitter.Template array>,
        ?discoverOnCreate: bool,
        ?renderFrame: CompanionRenderRequest -> TerminalFrame.Image
    ) =
    let renderer =
        new CompanionRenderer(64, defaultArg glyphAtlas CompanionEncoder.packagedAtlas)

    let sleepSeconds =
        defaultArg inactivitySleepSeconds AvatarDirector.defaultSleepSeconds

    let runner = AvatarDirectorRunner(sleepSeconds)
    let clock = runner.Clock

    let mutable packs: CompanionPack list = []
    let mutable errors = []
    let mutable output: DirectorOutput option = None
    let mutable selected: CompanionPack option = None
    let mutable options = CompanionOptions.defaults
    let mutable columns, rows = 0, 0
    let mutable cellWidth, cellHeight = 8, 16
    let mutable image: TerminalFrame.Image option = None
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

    let setPacks (discovered: CompanionPack list, problems: string list) =
        packs <- discovered
        faulted <- Set.intersect faulted (discovered |> Seq.map (fun pack -> pack.Id, pack.AssetRevision) |> Set.ofSeq)
        errors <- problems
        image <- None

    do
        if defaultArg discoverOnCreate true then
            companionsDirectory
            |> Option.map CompanionCatalog.discover
            |> Option.defaultValue ([], [])
            |> setPacks

    let renderGate = obj ()

    let work =
        Channel.CreateBounded<CompanionRenderRequest>(
            BoundedChannelOptions(1, FullMode = BoundedChannelFullMode.DropOldest)
        )

    let cancellation = new CancellationTokenSource()
    let token = cancellation.Token
    let mutable requested: CompanionRenderRequest option = None

    let mutable completed: (CompanionRenderRequest * Result<TerminalFrame.Image, Choice<string, string>>) option =
        None

    let mutable idle =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable cacheHits, cacheMisses, readyHits = 0L, 0L, 0L
    do idle.SetResult()

    let worker =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    try
                        try
                            while not token.IsCancellationRequested do
                                let! request = work.Reader.ReadAsync token
                                token.ThrowIfCancellationRequested()

                                let rendered =
                                    try
                                        Ok((defaultArg renderFrame renderer.Render) request)
                                    with
                                    | CompanionAtlasUnavailable message -> Error(Choice1Of2 message)
                                    | (:? InvalidDataException | :? IOException | :? UnauthorizedAccessException) as error ->
                                        Error(Choice2Of2 error.Message)

                                lock renderGate (fun () ->
                                    cacheHits <- renderer.CacheHits
                                    cacheMisses <- renderer.CacheMisses

                                    if not token.IsCancellationRequested && requested = Some request then
                                        completed <- Some(request, rendered)
                                        idle.TrySetResult() |> ignore
                                        invalidate ())
                        with
                        | :? OperationCanceledException when token.IsCancellationRequested -> ()
                        // boundary: The render worker propagates unexpected failures to waiters and shutdown.
                        | error ->
                            lock renderGate (fun () -> idle.TrySetException error |> ignore)
                            return raise error
                    finally
                        (renderer :> IDisposable).Dispose()
                })
        )

    let resetRender () =
        lock renderGate (fun () ->
            requested <- None
            completed <- None
            idle.TrySetResult() |> ignore)

        image <- None

    let takeCompleted () =
        if worker.IsFaulted then
            worker.GetAwaiter().GetResult()

        let ready =
            lock renderGate (fun () ->
                let value = completed
                completed <- None
                value)

        match ready with
        | Some(request, result) when
            selected
            |> Option.exists (fun pack -> pack.Id = request.Pack.Id && pack.AssetRevision = request.Pack.AssetRevision)
            ->
            match result with
            | Ok frame when request.Columns = columns && request.Rows = rows -> image <- Some frame
            | Ok _ -> ()
            | Error problem ->
                resetRender ()

                match problem with
                | Choice1Of2 message ->
                    charsUnavailable <- true
                    notice <- Some message
                | Choice2Of2 message ->
                    faulted <- faulted.Add(request.Pack.Id, request.Pack.AssetRevision)
                    selected <- None
                    notice <- Some($"Companion disabled (%s{request.Pack.Id}): %s{message}")

                cancelWakeup ()
        | _ -> ()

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
              yield! runner.NextWakeup input |> Option.toList ]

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
            lock wakeupGate (fun () -> wakeup <- Some source)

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

    let nextDisplay (mode: CellDisplay) =
        if supportsDisplay mode.Next then
            mode.Next
        else
            mode.Next.Next

    let backdropElement height (avatar: AvatarInteraction) dispatch (frame: TerminalFrame.Image option) =
        let nextMode =
            match avatar.display with
            | StageDisplay.Companion mode -> Some(nextDisplay mode)
            | StageDisplay.Pmx _ -> None

        let draw painter =
            frame |> Option.iter (fun value -> value.Draw(painter, enableGraphics = false))

        let configurePointer (bindings: Bindings) =
            bindings.Click <-
                Some(fun args ->
                    let material =
                        frame
                        |> Option.map (fun value ->
                            let struct (material, _) = value.Hit(args.LocalColumn, args.LocalRow) in material)
                        |> Option.defaultValue -1

                    if material >= 0 then
                        runner.Poke()
                        invalidate ()
                    elif not avatar.uiHidden then
                        dispatch (ClientAction.FocusRegion FocusRegion.Composer))

        Ui.canvas
            { Measure = fun _ -> height
              Focusable = avatar.uiHidden
              Draw = draw }
        |> Ui.noSelect
        |> Ui.key AvatarControl.Stage.key
        |> Ui.inRegion FocusRegion.Avatar
        |> Ui.fill
        |> Ui.bind (fun bindings ->
            if avatar.uiHidden then
                TerminalKeys.configureStage
                    bindings
                    (fun () ->
                        match nextMode with
                        | Some mode ->
                            dispatch (ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionDisplay mode))
                        | None -> ())
                    (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                    None)
        |> Ui.bind configurePointer

    let disposal =
        lazy
            (lock renderGate (fun () ->
                disposed <- true
                cancellation.Cancel()
                requested <- None
                completed <- None
                idle.TrySetCanceled() |> ignore)

             cancelWakeup ()
             image <- None

             task {
                 try
                     try
                         do! worker
                     with :? OperationCanceledException when token.IsCancellationRequested ->
                         ()
                 finally
                     cancellation.Dispose()
             })

    member _.BeforeFrame() =
        takeCompleted ()
        let pending = notice
        notice <- None
        pending

    member _.Packs = packs
    member _.DiscoveryErrors = errors
    member _.Output = output
    member _.CacheHits = lock renderGate (fun () -> cacheHits + readyHits)
    member _.CacheMisses = lock renderGate (fun () -> cacheMisses)

    member _.WakeupScheduled =
        wakeup |> Option.exists (fun source -> not source.IsCancellationRequested)

    member _.Suspend() =
        cancelWakeup ()
        resetRender ()

    member _.SetPacks(catalog) =
        setPacks catalog
        resetRender ()
        invalidate ()

    member _.WaitForRenderAsync() = lock renderGate (fun () -> idle.Task)

    member _.Resolve(snapshot: ClientSnapshot) =
        let model, provider = AvatarDirectorBridge.activeCharacterHint snapshot

        CompanionCatalog.resolve snapshot.preferences.companion.Mode model provider (Some "deepseek") packs
        |> Option.filter (fun pack -> not (faulted.Contains(pack.Id, pack.AssetRevision)))

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let width, height = capabilities.CellPixels |> Option.defaultValue (8, 16)
        cellWidth <- Math.Clamp(width, 1, 128)
        cellHeight <- Math.Clamp(height, 1, 255)

    member _.NotifyUserActivity() = runner.NotifyUserActivity()

    member this.Publish(width, height, avatar: AvatarInteraction, snapshot: ClientSnapshot) =
        if columns <> width || rows <> height then
            image <- None

        columns <- width
        rows <- height
        options <- snapshot.preferences.companion

        selected <-
            if snapshot.preferences.avatar.IsSome then
                None
            else
                this.Resolve snapshot

        let struct (input, value, _) =
            runner.Publish(Stopwatch.GetTimestamp(), snapshot, ignore)


        output <- Some value

        if canRender width height avatar then
            schedule input value
        else
            cancelWakeup ()
            resetRender ()

    member _.Poke(column, row) =
        match image with
        | Some frame when let struct (material, _) = frame.Hit(column, row) in material >= 0 ->
            runner.Poke()
            invalidate ()
            true
        | _ -> false

    member _.NextDisplay(mode: CellDisplay) = nextDisplay mode

    member _.CanRenderBackdrop(width, height, avatar) = canRender width height avatar

    member _.RenderBackdrop
        (width, height, avatar: AvatarInteraction, dispatch: ClientAction -> unit, palette: TerminalPalette)
        =
        takeCompleted ()

        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when
            width = columns && height = rows && canRender width height avatar
            ->
            let progress, previousFace = AvatarDirector.faceDissolve clock.Time value

            let struct (backdrop, foreground) = TerminalTheme.stageColors palette

            let request =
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

            lock renderGate (fun () ->
                if not disposed then
                    if requested <> Some request then
                        completed <- None
                        requested <- Some request

                        if idle.Task.IsCompleted then
                            idle <- TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        work.Writer.TryWrite request |> ignore
                    elif image.IsSome then
                        readyHits <- readyHits + 1L)

            takeCompleted ()

            image
            |> Option.map (fun frame -> backdropElement height avatar dispatch (Some frame))
        | _ ->
            image <- None
            None

    member _.LayoutBackdrop(width, height, avatar: AvatarInteraction, dispatch) =
        match selected, output, avatar.display with
        | Some _, Some _, StageDisplay.Companion _ when
            width = columns && height = rows && canRender width height avatar
            ->
            Some(backdropElement height avatar dispatch None)
        | _ -> None

    member _.RenderDiagnostics(avatar: AvatarInteraction, palette: TerminalPalette) =
        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when avatar.diagnostics && not avatar.uiHidden ->
            [ sprintf "GALATEA / COMPANION · %s" pack.Id
              sprintf "%A / %A / %A" value.Pose value.Emotion value.Gaze
              sprintf
                  "%A · cache %d hits / %d misses"
                  mode
                  (lock renderGate (fun () -> cacheHits + readyHits))
                  (lock renderGate (fun () -> cacheMisses)) ]
            |> List.map (fun line -> [ Ui.span line (TerminalTheme.foreground palette.Muted) ])
            |> Ui.spans Ellipsis
            |> Ui.fixedWidth 60
            |> Ui.fixedHeight 3
            |> Ui.frostedScrim palette.Scrim 0.76
            |> Ui.placed 2 1
            |> Some
        | _ -> None

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(disposal.Value)
