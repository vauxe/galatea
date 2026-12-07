namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal

type private CompanionRenderFailure =
    | GlyphAtlasUnavailable of string
    | PackAssetReadFailed of string

[<NoComparison>]
type private RenderResult =
    {
        version: int64
        frame: Result<TerminalFrame.Image, CompanionRenderFailure>
        worker: int
        hits: int64
        misses: int64
    }

[<NoComparison>]
type private RenderJob =
    {
        version: int64
        request: CompanionRenderRequest
        reply: TaskCompletionSource<RenderResult option>
        mutable started: bool
    }

[<NoComparison>]
type private DesiredFrames =
    {
        version: int64
        stage: RenderJob option
        gallery: RenderJob list
    }

/// Owns one deadline. Disposing the timer waits for callbacks already in progress.
type private CompanionWakeup(getTimestamp: unit -> int64, invalidate: unit -> unit) as this =
    let gate = Lock()
    let mutable deadline: (AnimationTime * float) option = None
    let mutable failure: ExceptionDispatchInfo | null = null

    let timer =
        new Timer((fun _ -> this.Tick()), (null: objnull), Timeout.Infinite, Timeout.Infinite)

    let arm seconds =
        timer.Change(TimeSpan.FromMilliseconds(max 1. (ceil (seconds * 1000.))), Timeout.InfiniteTimeSpan)
        |> ignore

    member private _.Tick() =
        try
            let now = getTimestamp ()

            let due =
                Galatea.Sync.withLock gate (fun () ->
                    match deadline with
                    | None -> false
                    | Some(timeline, at) ->
                        let remaining = at - timeline.At now

                        if remaining > 0. then
                            arm remaining
                            false
                        else
                            deadline <- None
                            true)

            if due then
                invalidate ()
        // boundary: Frame preparation and shutdown propagate the timer callback failure.
        with error ->
            Interlocked.CompareExchange(&failure, ExceptionDispatchInfo.Capture error, null)
            |> ignore

    member _.Schedule(timeline: AnimationTime, at) =
        let remaining = at - timeline.At(getTimestamp ())

        Galatea.Sync.withLock gate (fun () ->
            deadline <- Some(timeline, at)
            arm remaining)

    member _.Cancel() =
        Galatea.Sync.withLock gate (fun () ->
            if deadline.IsSome then
                deadline <- None
                timer.Change(Timeout.Infinite, Timeout.Infinite) |> ignore)

    member _.Scheduled = Galatea.Sync.withLock gate (fun () -> deadline.IsSome)

    member _.Check() =
        match Volatile.Read(&failure) with
        | null -> ()
        | error -> error.Throw()

    member _.CloseAsync() = timer.DisposeAsync()

[<RequireQualifiedAccess>]
type internal CompanionDiscoveryWarning =
    | Show of string
    | Clear

/// The UI owns acting state; each render worker owns its bitmap and frame caches.
type internal CompanionView
    (
        invalidate: unit -> unit,
        ?glyphAtlas: Lazy<GlyphFitter.Template array>,
        ?renderFrame: CompanionRenderRequest -> TerminalFrame.Image,
        ?getTimestamp: unit -> int64
    ) =
    let getTimestamp = defaultArg getTimestamp Stopwatch.GetTimestamp

    let mutable discoveryProblems = []
    let mutable reportedDiscoveryProblems = Some []
    let mutable output: DirectorOutput option = None
    let mutable selected: CompanionPack option = None
    let mutable previewing = false
    let mutable options = CompanionOptions.defaults
    let mutable columns, rows = 0, 0
    let mutable cellWidth, cellHeight = 8, 16
    let mutable image: (CompanionRenderRequest * TerminalFrame.Image) option = None
    let mutable disposed = false
    let mutable faulted = Set.empty
    let mutable charsUnavailable = false
    let mutable renderNotice: string option = None

    let packKey (pack: CompanionPack) = pack.Identity
    let healthy pack = not (faulted.Contains(packKey pack))

    let supportsDisplay mode =
        mode <> CellDisplay.Chars || not charsUnavailable

    let renderable width height mode =
        not disposed
        && supportsDisplay mode
        && CompanionRenderer.shouldRender width height

    let backdropAvailable width height =
        output.IsSome
        && width = columns
        && height = rows
        && Option.exists healthy selected
        && renderable width height options.Display

    let matchesSelection (request: CompanionRenderRequest) =
        request.Columns = columns
        && request.Rows = rows
        && (selected
            |> Option.exists (fun pack -> pack.Identity = request.Pack.Identity && healthy pack))

    let setPacks (discovered: CompanionPack list, problems: string list) =
        faulted <- Set.intersect faulted (discovered |> Seq.map packKey |> Set.ofSeq)
        discoveryProblems <- List.sort problems

        if discoveryProblems.IsEmpty && reportedDiscoveryProblems <> Some [] then
            // Reset deduplication even if another scan arrives before the next frame.
            reportedDiscoveryProblems <- None

        if not previewing then
            let present pack =
                discovered
                |> List.exists (fun (candidate: CompanionPack) -> candidate.Identity = packKey pack)

            selected <- selected |> Option.filter present
            image <- image |> Option.filter (fun (request, _) -> present request.Pack)

    let workerCount = min 4 (max 1 Environment.ProcessorCount)
    let cancellation = new CancellationTokenSource()
    let token = cancellation.Token

    let empty =
        {
            version = 0L
            stage = None
            gallery = []
        }

    let mutable desired = empty
    let mutable acceptedStage = 0L
    let mutable completedGallery = []
    let cacheStats = Array.create workerCount (struct (0L, 0L))
    let mutable readyHits = 0L

    let cacheHits () =
        readyHits + Array.sumBy (fun struct (hits, _) -> hits) cacheStats

    let cacheMisses () =
        Array.sumBy (fun struct (_, misses) -> misses) cacheStats

    let recordStats result =
        let struct (hits, misses) = cacheStats[result.worker]
        cacheStats[result.worker] <- struct (max hits result.hits, max misses result.misses)

    let mutable speakingFace: struct (DirectorEmotion * BlinkPhase * float) option =
        None

    let job request =
        {
            version = desired.version + 1L
            request = request
            reply = TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)
            started = false
        }

    let retire job = job.reply.TrySetResult None |> ignore

    let renderGate = Lock()

    let signal () =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable idle = signal ()
    do idle.SetResult()
    let mutable changed = signal ()
    let active = Array.create workerCount false
    let mutable workerFailure: ExceptionDispatchInfo | null = null

    let pending job = not job.reply.Task.IsCompleted

    let completeIdle () =
        if
            not (Array.exists id active)
            && not (Option.exists pending desired.stage || List.exists pending desired.gallery)
        then
            idle.TrySetResult() |> ignore

    let notifyWorkers () =
        let previous = changed
        changed <- signal ()
        previous.SetResult()

    let claim worker =
        Galatea.Sync.withLock renderGate (fun () ->
            let next =
                if token.IsCancellationRequested || not (isNull workerFailure) then
                    None
                else
                    match desired.stage |> Option.filter pending with
                    // Keep the stage cache on one worker and draw it before taking more tiles.
                    | Some job when worker = 0 -> Some(job, true)
                    | Some _ -> None
                    | None ->
                        desired.gallery
                        |> List.tryFind (fun job -> not job.started && pending job)
                        |> Option.map (fun job -> job, false)

            match next with
            | Some(job, stage) ->
                job.started <- true
                active[worker] <- true
                Ok(job, stage)
            | None -> Error(changed.Task, desired.gallery.IsEmpty))

    let atlas = defaultArg glyphAtlas CompanionEncoder.packagedAtlas

    let runWorker worker =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    let mutable renderer = None
                    let mutable hits, misses = 0L, 0L

                    let release () =
                        renderer
                        |> Option.iter (fun (cache: CompanionRenderer) ->
                            hits <- hits + cache.CacheHits
                            misses <- misses + cache.CacheMisses
                            renderer <- None
                            (cache :> IDisposable).Dispose())

                    try
                        try
                            let render request =
                                match renderFrame with
                                | Some render -> render request
                                | None ->
                                    let cache =
                                        match renderer with
                                        | Some cache -> cache
                                        | None ->
                                            let cache = new CompanionRenderer(64, atlas)
                                            renderer <- Some cache
                                            cache

                                    cache.Render request

                            while not token.IsCancellationRequested do
                                match claim worker with
                                | Error(signal, galleryEmpty) ->
                                    if worker > 0 && galleryEmpty then
                                        release ()

                                    do! signal.WaitAsync token
                                | Ok(job, stage) ->
                                    let frame =
                                        try
                                            Ok(render job.request)
                                        with
                                        | CompanionAtlasUnavailable message -> Error(GlyphAtlasUnavailable message)
                                        | (:? InvalidDataException | :? IOException | :? UnauthorizedAccessException) as error ->
                                            Error(PackAssetReadFailed error.Message)

                                    let result =
                                        {
                                            version = job.version
                                            frame = frame
                                            worker = worker
                                            hits =
                                                hits + (renderer |> Option.map _.CacheHits |> Option.defaultValue 0L)
                                            misses =
                                                misses
                                                + (renderer |> Option.map _.CacheMisses |> Option.defaultValue 0L)
                                        }

                                    if job.reply.TrySetResult(Some result) && not token.IsCancellationRequested then
                                        invalidate ()

                                    Galatea.Sync.withLock renderGate (fun () ->
                                        active[worker] <- false
                                        completeIdle ()

                                        if stage then
                                            notifyWorkers ())
                        with
                        | :? OperationCanceledException when token.IsCancellationRequested -> ()
                        // boundary: Stop the pool and propagate a worker failure to current and future idle waiters.
                        | error ->
                            Galatea.Sync.withLock renderGate (fun () ->
                                if isNull workerFailure then
                                    Volatile.Write(&workerFailure, ExceptionDispatchInfo.Capture error)

                                if idle.Task.IsCompletedSuccessfully then
                                    idle <- signal ()

                                idle.TrySetException error |> ignore)

                            cancellation.Cancel()
                            ExceptionDispatchInfo.Throw error
                    finally
                        release ()
                        Galatea.Sync.withLock renderGate (fun () -> active[worker] <- false)
                })
        )

    let workers = Array.init workerCount runWorker |> Task.WhenAll

    let checkWorker () =
        match Volatile.Read(&workerFailure) with
        | null -> ()
        | error -> error.Throw()

    let ready job =
        if job.reply.Task.IsCompletedSuccessfully then
            job.reply.Task.Result
            |> Option.filter (fun result -> result.version = job.version)
        else
            None

    let publish next =
        Galatea.Sync.withLock renderGate (fun () ->
            if idle.Task.IsCompletedSuccessfully then
                idle <- signal ()

            match desired.stage, next.stage with
            | Some old, next when next |> Option.forall (fun job -> job.version <> old.version) -> retire old
            | _ -> ()

            if not (obj.ReferenceEquals(desired.gallery, next.gallery)) then
                for old in desired.gallery do
                    if not (next.gallery |> List.exists (fun job -> obj.ReferenceEquals(job, old))) then
                        retire old

            desired <-
                { next with
                    version = desired.version + 1L
                }

            completeIdle ()
            notifyWorkers ())

    let clearRequest () =
        speakingFace <- None

        if desired.stage.IsSome then
            publish { desired with stage = None }

    let resetRender () =
        clearRequest ()
        image <- None

    let wakeup = CompanionWakeup(getTimestamp, invalidate)

    let reportFailure request problem =
        match problem with
        | GlyphAtlasUnavailable message ->
            charsUnavailable <- true
            renderNotice <- Some message
        | PackAssetReadFailed message ->
            faulted <- faulted.Add(packKey request.Pack)
            renderNotice <- Some($"Companion disabled (%s{request.Pack.Id}): %s{message}")

    let takeCompleted () =
        checkWorker ()
        wakeup.Check()

        match
            desired.stage
            |> Option.filter (fun job -> job.version <> acceptedStage)
            |> Option.bind (fun job -> ready job |> Option.map (fun result -> job, result))
        with
        | Some(job, result) ->
            acceptedStage <- job.version
            recordStats result
            let request = job.request

            if
                matchesSelection request
                && request.CellPixelWidth = cellWidth
                && request.CellPixelHeight = cellHeight
            then
                match result.frame with
                | Ok frame -> image <- Some(request, frame)
                | Error problem ->
                    resetRender ()
                    reportFailure request problem
                    selected <- None
                    wakeup.Cancel()
        | _ -> ()

    let schedule (performance: StagePerformance) =
        let now = performance.Now
        let value = performance.Output

        let transitionDuration =
            match value.Transition with
            | TransitionCurve.FaceDissolve duration -> duration
            | TransitionCurve.PoseCut _
            | TransitionCurve.SnappyCut -> 0.

        let deadlines =
            [
                if now < value.TransitionStartedAt + transitionDuration then
                    yield min (now + 0.04) (value.TransitionStartedAt + transitionDuration)
                yield! AvatarDirector.nextBlinkWakeup now value |> Option.toList
                yield! performance.Wakeup |> Option.toList
            ]

        match
            deadlines
            |> List.filter (fun deadline -> deadline > now)
            |> List.sort
            |> List.tryHead
        with
        | None -> wakeup.Cancel()
        | Some at -> wakeup.Schedule(performance.Timeline, at)

    let nextDisplay (mode: CellDisplay) =
        if supportsDisplay mode.Next then
            mode.Next
        else
            mode.Next.Next

    let poke frame column row =
        match frame with
        | Some(request, (value: TerminalFrame.Image)) when
            image.IsSome
            && matchesSelection request
            && (let struct (material, _) = value.Hit(column, row) in material >= 0)
            ->
            true
        | _ -> false

    let backdropElement height (avatar: AvatarInteraction) dispatch onPoke draw frame =
        let nextMode = nextDisplay options.Display

        let configurePointer (bindings: Bindings) =
            bindings.Click <-
                Some(fun args ->
                    if poke frame args.LocalColumn args.LocalRow then
                        onPoke ()
                    elif not avatar.uiHidden then
                        dispatch (ClientAction.FocusRegion FocusRegion.Composer))

        Ui.canvas
            {
                Measure = fun _ -> height
                Focusable = avatar.uiHidden
                Draw = draw
            }
        |> Ui.noSelect
        |> Ui.key AvatarControl.Stage.key
        |> Ui.inRegion FocusRegion.Avatar
        |> Ui.fill
        |> Ui.bind (fun bindings ->
            if avatar.uiHidden then
                TerminalKeys.configureStage
                    bindings
                    (fun () ->
                        dispatch (ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionDisplay nextMode)))
                    (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                    None)
        |> Ui.bind configurePointer

    let disposal =
        lazy
            (task {
                disposed <- true
                wakeup.Cancel()

                Galatea.Sync.withLock renderGate (fun () ->
                    idle.TrySetCanceled() |> ignore
                    desired.stage |> Option.iter retire
                    desired.gallery |> List.iter retire
                    desired <- empty)

                image <- None

                try
                    do! cancellation.CancelAsync()
                    do! Task.WhenAll(wakeup.CloseAsync().AsTask(), workers)
                    wakeup.Check()
                finally
                    cancellation.Dispose()
            })

    member _.BeforeFrame() =
        takeCompleted ()

        completedGallery <-
            desired.gallery
            |> List.choose (fun job ->
                match ready job with
                | Some result ->
                    recordStats result

                    match result.frame with
                    | Ok image when healthy job.request.Pack && supportsDisplay job.request.Mode ->
                        Some(job.request, image)
                    | Error problem when healthy job.request.Pack && supportsDisplay job.request.Mode ->
                        reportFailure job.request problem
                        None
                    | _ -> None
                | None -> None)

        let pending = renderNotice
        renderNotice <- None
        pending

    member _.TakeDiscoveryWarningChange() =
        if reportedDiscoveryProblems = Some discoveryProblems then
            None
        else
            reportedDiscoveryProblems <- Some discoveryProblems

            match discoveryProblems with
            | [] -> Some CompanionDiscoveryWarning.Clear
            | [ problem ] -> Some(CompanionDiscoveryWarning.Show problem)
            | first :: _ ->
                Some(
                    CompanionDiscoveryWarning.Show $"Companion packs skipped (%d{discoveryProblems.Length}): %s{first}"
                )

    member _.Output = output
    member _.CacheHits = cacheHits ()
    member _.CacheMisses = cacheMisses ()

    member _.WakeupScheduled = wakeup.Scheduled

    member _.Suspend() =
        selected <- None
        wakeup.Cancel()
        resetRender ()

    member _.ObserveCatalog(catalog) = setPacks catalog

    member _.WaitForRenderAsync() =
        Galatea.Sync.withLock renderGate (fun () -> idle.Task)

    member _.NextCharacter(mode, resolved, packs: CompanionPack list) =
        let current =
            match mode with
            | CompanionMode.Off -> None
            | CompanionMode.Character id -> Some id
            | CompanionMode.Auto -> resolved

        let candidates =
            packs
            |> List.map _.Id
            |> List.filter CompanionValidation.validId
            |> List.distinctBy _.ToLowerInvariant()
            |> List.filter (fun id ->
                CompanionCatalog.resolve (CompanionMode.Character id) None None None packs
                |> Option.exists healthy)

        match mode, candidates with
        | CompanionMode.Off, _
        | _, [] -> None
        | _, first :: _ ->
            let index =
                candidates
                |> List.tryFindIndex (fun id ->
                    current
                    |> Option.exists (fun value -> String.Equals(id, value, StringComparison.OrdinalIgnoreCase)))

            match index with
            | Some index when candidates.Length > 1 -> Some candidates[(index + 1) % candidates.Length]
            | Some _ -> None
            | None -> Some first

    member _.IsHealthy(pack) = healthy pack

    member _.GalleryRequest(width, height, appearance: CompanionOptions, pack, silhouette, palette) =
        let struct (backdrop, foreground) = TerminalTheme.stageColors palette

        {
            Pack = pack
            Columns = width
            Rows = height
            CellPixelWidth = cellWidth
            CellPixelHeight = cellHeight
            Pose = if silhouette then PoseSlot.Natural else PoseSlot.Proud
            FaceKey = if silhouette then "calm_open" else "cheerful_open"
            PreviousFaceKey = None
            DissolveProgress = 1.f
            Emote =
                if silhouette then
                    EmoteOverlay.NoEmote
                else
                    EmoteOverlay.Sparkle
            EmotesEnabled = appearance.Emotes
            FitCanvas = true
            Silhouette = silhouette
            Mode = appearance.Display
            Color = appearance.Color
            BackdropColor = backdrop
            ForegroundColor = foreground
        }

    member _.GalleryFrame(request) =
        completedGallery
        |> List.tryPick (fun (key, frame) -> if key = request then Some frame else None)

    member _.RequestGallery(requests) =
        let same job request = job.request = request

        if
            not disposed
            && not (
                List.length desired.gallery = List.length requests
                && List.forall2 same desired.gallery requests
            )
        then
            let jobs = Collections.Generic.Dictionary<CompanionRenderRequest, RenderJob>()

            for existing in desired.gallery do
                jobs[existing.request] <- existing

            let gallery =
                requests
                |> List.map (fun request ->
                    match jobs.TryGetValue request with
                    | true, existing -> existing
                    | _ ->
                        let created = job request
                        jobs.Add(request, created)
                        created)

            if gallery.IsEmpty then
                completedGallery <- []

            publish { desired with gallery = gallery }

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let width, height = capabilities.CellPixels |> Option.defaultValue (8, 16)
        let width, height = Math.Clamp(width, 1, 128), Math.Clamp(height, 1, 255)

        if width <> cellWidth || height <> cellHeight then
            cellWidth <- width
            cellHeight <- height
            image <- None
            speakingFace <- None

            publish
                { desired with
                    stage = None
                    gallery = []
                }

    member this.Publish
        (
            width,
            height,
            appearance: CompanionOptions,
            pack,
            palette: TerminalPalette,
            preview,
            performance: StagePerformance
        ) =
        let sameSize = columns = width && rows = height

        if
            not sameSize
            || previewing <> preview
            || Option.map (fun (p: CompanionPack) -> p.Identity) selected
               <> Option.map (fun (p: CompanionPack) -> p.Identity) pack
            || (not preview && image.IsNone)
        then
            image <-
                match pack with
                | Some target when not preview ->
                    let warm =
                        { this.GalleryRequest(width, height, appearance, target, false, palette) with
                            FitCanvas = false
                        }

                    this.GalleryFrame warm
                    |> Option.map (fun frame -> warm, frame)
                    |> Option.orElseWith (fun () ->
                        image
                        |> Option.filter (fun (key, _) ->
                            sameSize
                            && (not previewing
                                || (key.Pack.Identity = target.Identity
                                    && key.Mode = warm.Mode
                                    && key.Color = warm.Color
                                    && key.CellPixelWidth = warm.CellPixelWidth
                                    && key.CellPixelHeight = warm.CellPixelHeight
                                    && key.EmotesEnabled = warm.EmotesEnabled
                                    && key.BackdropColor = warm.BackdropColor
                                    && key.ForegroundColor = warm.ForegroundColor))))
                | _ -> None

        columns <- width
        rows <- height
        options <- appearance
        selected <- pack
        previewing <- preview

        let value = performance.Output

        if not value.Speaking || performance.IdentityChanged then
            speakingFace <- None

        output <- Some value

        match pack with
        | Some pack when backdropAvailable width height ->
            let now = performance.Now
            let mode = appearance.Display
            let progress, previousFace = AvatarDirector.faceDissolve now value

            let struct (backdrop, foreground) = TerminalTheme.stageColors palette

            let request =
                {
                    Pack = pack
                    Pose = value.Pose
                    FaceKey = value.FaceKey
                    PreviousFaceKey = previousFace
                    DissolveProgress = progress
                    Emote = value.Emote
                    FitCanvas = false
                    Silhouette = false
                    EmotesEnabled = options.Emotes
                    Columns = width
                    Rows = height
                    CellPixelWidth = cellWidth
                    CellPixelHeight = cellHeight
                    Mode = mode
                    Color = appearance.Color
                    BackdropColor = backdrop
                    ForegroundColor = foreground
                }

            if not disposed then
                let requested = desired.stage |> Option.map _.request
                let lipSilent = value.Lip = LipStep.Closed && performance.LipSilent

                let request =
                    match requested, speakingFace with
                    | Some previous, Some struct (emotion, blink, updatedAt) when
                        value.Speaking
                        && value.Emotion = emotion
                        && value.Blink = blink
                        && request.FaceKey <> previous.FaceKey
                        && now - updatedAt < 0.18
                        && not lipSilent
                        && previous =
                            { request with
                                FaceKey = previous.FaceKey
                                PreviousFaceKey = previous.PreviousFaceKey
                                DissolveProgress = previous.DissolveProgress
                            }
                        ->
                        previous
                    | _ -> request

                if lipSilent then
                    speakingFace <- None
                elif value.Speaking then
                    let updatedAt =
                        match requested with
                        | Some previous when previous.FaceKey = request.FaceKey ->
                            speakingFace |> Option.map (fun struct (_, _, updatedAt) -> updatedAt)
                        | _ -> Some now

                    speakingFace <- updatedAt |> Option.map (fun time -> struct (value.Emotion, value.Blink, time))

                if not (requested |> Option.exists ((=) request)) then
                    publish
                        { desired with
                            stage = Some(job request)
                        }
                elif image |> Option.exists (fun (rendered, _) -> rendered = request) then
                    readyHits <- readyHits + 1L

            schedule performance
        | _ ->
            wakeup.Cancel()
            resetRender ()

    member _.Hit(column, row) = poke image column row

    member _.NextDisplay(mode: CellDisplay) = nextDisplay mode

    member _.CanRenderTile(width, height, appearance: CompanionOptions, pack) =
        not disposed
        && supportsDisplay appearance.Display
        && healthy pack
        && WorkerProtocol.validDimensions width height

    member _.CanPreview(width, height, appearance: CompanionOptions, pack) =
        healthy pack && renderable width height appearance.Display

    member _.CanRenderBackdrop(width, height) =
        Option.exists healthy selected && renderable width height options.Display

    member _.RenderBackdrop
        (width, height, avatar: AvatarInteraction, dispatch: ClientAction -> unit, onPoke, palette: TerminalPalette)
        =
        if backdropAvailable width height then
            let struct (backdrop, foreground) = TerminalTheme.stageColors palette

            let frame =
                image
                |> Option.filter (fun (rendered, _) ->
                    rendered.BackdropColor = backdrop && rendered.ForegroundColor = foreground)

            let draw (painter: Painter) =
                match frame with
                | Some(_, value) -> value.Draw(painter, enableGraphics = false)
                | None ->
                    let struct (r, g, b) = backdrop
                    painter.FillAll(Style.Default |> Style.withBackground (Rgb(r, g, b)))

            Some(backdropElement height avatar dispatch onPoke draw frame)
        else
            None

    member _.RenderDiagnostics(columns, avatar: AvatarInteraction, palette: TerminalPalette) =
        let titleCase (key: string) =
            Char.ToUpperInvariant(key[0]).ToString() + key.Substring(1)

        match selected, output with
        | Some pack, Some value when avatar.diagnostics && not avatar.uiHidden ->
            let gaze =
                match value.Gaze with
                | DirectorGaze.Viewer -> "Viewer"
                | DirectorGaze.Composer -> "Composer"
                | DirectorGaze.Workspace -> "Workspace"
                | DirectorGaze.Distant -> "Distant"

            [
                $"GALATEA / COMPANION · {pack.Id}"
                $"{titleCase (PoseSlot.key value.Pose)} / {titleCase (DirectorEmotion.key value.Emotion)} / {gaze}"
                $"{(titleCase options.Display.Key)} · cache {cacheHits ()} hits / {cacheMisses ()} misses"
            ]
            |> List.map (fun line -> [ Ui.span line (TerminalTheme.foreground palette.Muted) ])
            |> Ui.spans Ellipsis
            |> (fun overlay -> overlay |> Ui.fixedWidth (min (UiMeasure.width overlay) (max 1 (columns - 4))))
            |> Ui.fixedHeight 3
            |> Some
        | _ -> None

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(disposal.Value)
