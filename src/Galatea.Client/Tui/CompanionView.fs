namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal

type private CompanionRenderFailure =
    | GlyphAtlasUnavailable of string
    | PackAssetReadFailed of string

type private RenderResult =
    {
        Version: int64
        Frame: Result<TerminalFrame.Image, CompanionRenderFailure>
        Hits: int64
        Misses: int64
    }

type private RenderJob =
    {
        Version: int64
        Request: CompanionRenderRequest
        Reply: TaskCompletionSource<RenderResult option>
    }

type private DesiredFrames =
    {
        Version: int64
        Stage: RenderJob option
        Gallery: RenderJob list
    }

/// Owns one deadline. Disposing the timer waits for callbacks already in progress.
type private CompanionWakeup(getTimestamp: unit -> int64, invalidate: unit -> unit) as this =
    let gate = obj ()
    let mutable deadline: (AnimationTime * float) option = None
    let mutable failure: ExceptionDispatchInfo | null = null

    let timer =
        new Timer((fun _ -> this.Tick()), null, Timeout.Infinite, Timeout.Infinite)

    let arm seconds =
        timer.Change(TimeSpan.FromMilliseconds(max 1. (ceil (seconds * 1000.))), Timeout.InfiniteTimeSpan)
        |> ignore

    member private _.Tick() =
        try
            let now = getTimestamp ()

            let due =
                lock gate (fun () ->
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

        lock gate (fun () ->
            deadline <- Some(timeline, at)
            arm remaining)

    member _.Cancel() =
        lock gate (fun () ->
            if deadline.IsSome then
                deadline <- None
                timer.Change(Timeout.Infinite, Timeout.Infinite) |> ignore)

    member _.Scheduled = lock gate (fun () -> deadline.IsSome)

    member _.Check() =
        match Volatile.Read(&failure) with
        | null -> ()
        | error -> error.Throw()

    member _.CloseAsync() = timer.DisposeAsync()

[<RequireQualifiedAccess>]
type internal CompanionDiscoveryWarning =
    | Show of string
    | Clear

/// The UI owns acting state; the worker exclusively owns bitmap and frame caches.
type internal CompanionView
    (
        companionsDirectory: string option,
        invalidate: unit -> unit,
        ?inactivitySleepSeconds: float,
        ?glyphAtlas: Lazy<GlyphFitter.Template array>,
        ?discoverOnCreate: bool,
        ?renderFrame: CompanionRenderRequest -> TerminalFrame.Image,
        ?getTimestamp: unit -> int64
    ) =
    let sleepSeconds =
        defaultArg inactivitySleepSeconds AvatarDirector.defaultSleepSeconds

    let getTimestamp = defaultArg getTimestamp Stopwatch.GetTimestamp
    let runner = AvatarDirectorRunner(sleepSeconds, getTimestamp)
    let clock = runner.Clock

    let mutable packs: CompanionPack list = []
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

    let packAvailable pack =
        healthy pack
        && (previewing
            || (packs |> List.exists (fun candidate -> candidate.Identity = pack.Identity)))

    let supportsDisplay mode =
        mode <> CellDisplay.Chars || not charsUnavailable

    let renderable width height mode =
        not disposed
        && supportsDisplay mode
        && CompanionRenderer.shouldRender width height

    let canRender width height (avatar: AvatarInteraction) =
        match avatar.display with
        | StageDisplay.Companion mode -> (selected |> Option.exists packAvailable) && renderable width height mode
        | StageDisplay.Pmx _ -> false

    let backdropAvailable width height avatar =
        output.IsSome
        && width = columns
        && height = rows
        && canRender width height avatar

    let matchesSelection (request: CompanionRenderRequest) =
        request.Columns = columns
        && request.Rows = rows
        && (selected
            |> Option.exists (fun pack -> pack.Identity = request.Pack.Identity && packAvailable pack))

    let setPacks (discovered: CompanionPack list, problems: string list) =
        packs <- discovered
        faulted <- Set.intersect faulted (discovered |> Seq.map packKey |> Set.ofSeq)
        discoveryProblems <- List.sort problems

        if discoveryProblems.IsEmpty && reportedDiscoveryProblems <> Some [] then
            // Reset deduplication even if another scan arrives before the next frame.
            reportedDiscoveryProblems <- None

        image <- image |> Option.filter (fun (request, _) -> packAvailable request.Pack)

    do
        if defaultArg discoverOnCreate true then
            companionsDirectory
            |> Option.map CompanionCatalog.discover
            |> Option.defaultValue ([], [])
            |> setPacks

    let work =
        Channel.CreateBounded<DesiredFrames>(
            BoundedChannelOptions(
                1,
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            )
        )

    let cancellation = new CancellationTokenSource()
    let token = cancellation.Token

    let empty =
        {
            Version = 0L
            Stage = None
            Gallery = []
        }

    let mutable desired = empty
    let mutable acceptedStage = 0L
    let mutable cacheHits, cacheMisses, readyHits = 0L, 0L, 0L

    let mutable speakingFace: struct (DirectorEmotion * BlinkPhase * float) option =
        None

    let job request =
        {
            Version = desired.Version + 1L
            Request = request
            Reply = TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)
        }

    let retire job = job.Reply.TrySetResult None |> ignore

    let idleGate = obj ()

    let newIdle () =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable idle = newIdle ()
    do idle.SetResult()

    let worker =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    try
                        use renderer =
                            new CompanionRenderer(64, defaultArg glyphAtlas CompanionEncoder.packagedAtlas)

                        let render = defaultArg renderFrame renderer.Render
                        let mutable current = empty
                        let pending job = not job.Reply.Task.IsCompleted

                        while not token.IsCancellationRequested do
                            match work.Reader.TryRead() with
                            | true, latest -> current <- latest
                            | _ -> ()

                            match
                                current.Stage
                                |> Option.filter pending
                                |> Option.orElseWith (fun () -> current.Gallery |> List.tryFind pending)
                            with
                            | None ->
                                lock idleGate (fun () ->
                                    if current.Version = desired.Version then
                                        idle.TrySetResult() |> ignore)

                                let! next = work.Reader.ReadAsync token
                                current <- next
                            | Some job ->
                                let frame =
                                    try
                                        Ok(render job.Request)
                                    with
                                    | CompanionAtlasUnavailable message -> Error(GlyphAtlasUnavailable message)
                                    | (:? InvalidDataException | :? IOException | :? UnauthorizedAccessException) as error ->
                                        Error(PackAssetReadFailed error.Message)

                                let result =
                                    {
                                        Version = job.Version
                                        Frame = frame
                                        Hits = renderer.CacheHits
                                        Misses = renderer.CacheMisses
                                    }

                                if job.Reply.TrySetResult(Some result) && not token.IsCancellationRequested then
                                    invalidate ()
                    with
                    | :? OperationCanceledException when token.IsCancellationRequested -> ()
                    // boundary: Propagate a worker failure to current and future idle waiters.
                    | error ->
                        lock idleGate (fun () ->
                            if idle.Task.IsCompletedSuccessfully then
                                idle <- newIdle ()

                            idle.TrySetException error |> ignore)

                        return raise error
                })
        )

    let checkWorker () =
        if worker.IsFaulted then
            worker.GetAwaiter().GetResult()

    let ready job =
        if job.Reply.Task.IsCompletedSuccessfully then
            job.Reply.Task.Result
            |> Option.filter (fun result -> result.Version = job.Version)
        else
            None

    let publish next =
        lock idleGate (fun () ->
            if idle.Task.IsCompletedSuccessfully then
                idle <- newIdle ()

            match desired.Stage, next.Stage with
            | Some old, next when next |> Option.forall (fun job -> job.Version <> old.Version) -> retire old
            | _ -> ()

            if not (obj.ReferenceEquals(desired.Gallery, next.Gallery)) then
                for old in desired.Gallery do
                    if not (next.Gallery |> List.exists (fun job -> obj.ReferenceEquals(job, old))) then
                        retire old

            desired <-
                { next with
                    Version = desired.Version + 1L
                }

            work.Writer.TryWrite desired |> ignore)

    let clearRequest () =
        speakingFace <- None

        if desired.Stage.IsSome then
            publish { desired with Stage = None }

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
            desired.Stage
            |> Option.filter (fun job -> job.Version <> acceptedStage)
            |> Option.bind (fun job -> ready job |> Option.map (fun result -> job, result))
        with
        | Some(job, result) ->
            acceptedStage <- job.Version
            cacheHits <- max cacheHits result.Hits
            cacheMisses <- max cacheMisses result.Misses
            let request = job.Request

            if
                matchesSelection request
                && request.CellPixelWidth = cellWidth
                && request.CellPixelHeight = cellHeight
            then
                match result.Frame with
                | Ok frame -> image <- Some(request, frame)
                | Error problem ->
                    resetRender ()
                    reportFailure request problem
                    selected <- None
                    wakeup.Cancel()
        | _ -> ()

    let schedule (input: DirectorInput) (value: DirectorOutput) =
        let now = input.NowSeconds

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
                yield! runner.NextWakeup input |> Option.toList
            ]

        match
            deadlines
            |> List.filter (fun deadline -> deadline > now)
            |> List.sort
            |> List.tryHead
        with
        | None -> wakeup.Cancel()
        | Some at -> wakeup.Schedule(clock.Snapshot, at)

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
            runner.Poke()
            invalidate ()
            true
        | _ -> false

    let backdropElement height (avatar: AvatarInteraction) dispatch draw frame =
        let nextMode =
            match avatar.display with
            | StageDisplay.Companion mode -> Some(nextDisplay mode)
            | StageDisplay.Pmx _ -> None

        let configurePointer (bindings: Bindings) =
            bindings.Click <-
                Some(fun args ->
                    if not (poke frame args.LocalColumn args.LocalRow) && not avatar.uiHidden then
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
                        match nextMode with
                        | Some mode ->
                            dispatch (ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionDisplay mode))
                        | None -> ())
                    (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                    None)
        |> Ui.bind configurePointer

    let disposal =
        lazy
            (task {
                disposed <- true
                wakeup.Cancel()

                lock idleGate (fun () ->
                    idle.TrySetCanceled() |> ignore
                    cancellation.Cancel()
                    desired <- empty)

                image <- None

                try
                    do! wakeup.CloseAsync()
                    do! worker
                    wakeup.Check()
                finally
                    cancellation.Dispose()
            })

    member _.BeforeFrame() =
        takeCompleted ()

        for job in desired.Gallery do
            match ready job with
            | Some result ->
                cacheHits <- max cacheHits result.Hits
                cacheMisses <- max cacheMisses result.Misses

                match result.Frame with
                | Error problem when healthy job.Request.Pack && supportsDisplay job.Request.Mode ->
                    reportFailure job.Request problem
                | _ -> ()
            | None -> ()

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

    member _.Packs = packs
    member _.Output = output
    member _.CacheHits = cacheHits + readyHits
    member _.CacheMisses = cacheMisses

    member _.WakeupScheduled = wakeup.Scheduled

    member _.Suspend() =
        selected <- None
        wakeup.Cancel()
        resetRender ()

    member _.IncludeInstalled(pack: CompanionPack) =
        if packs |> List.exists (fun old -> old.Identity = pack.Identity) |> not then
            packs <- pack :: (packs |> List.filter (fun old -> old.Id <> pack.Id))

    member _.SetPacks(catalog) =
        setPacks catalog
        invalidate ()

    member _.WaitForRenderAsync() = lock idleGate (fun () -> idle.Task)

    member _.Resolve(snapshot: ClientSnapshot) =
        let model, provider = DirectorInput.activeCharacterHint snapshot

        let mode = snapshot.preferences.companion.Mode

        let hint =
            match mode, provider with
            | CompanionMode.Auto, Some name ->
                snapshot.conversationDefaults
                |> Option.bind _.config.providers
                |> Option.bind (Map.tryFind name)
                |> Option.bind (fun dto ->
                    ProviderKind.tryParse dto.kind
                    |> Result.toOption
                    |> Option.bind (fun kind -> ProviderPresets.characterForKindAndEndpoint kind name dto.base_url))
            | _ -> None

        CompanionCatalog.resolve mode model provider hint packs |> Option.filter healthy

    member this.NextCharacter(snapshot: ClientSnapshot) =
        let current =
            match snapshot.preferences.companion.Mode with
            | CompanionMode.Off -> None
            | CompanionMode.Character id -> Some id
            | CompanionMode.Auto -> this.Resolve snapshot |> Option.map _.Id

        let candidates =
            packs
            |> List.map _.Id
            |> List.filter CompanionValidation.validId
            |> List.distinctBy _.ToLowerInvariant()
            |> List.filter (fun id ->
                CompanionCatalog.resolve (CompanionMode.Character id) None None None packs
                |> Option.exists healthy)

        match snapshot.preferences.companion.Mode, candidates with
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
        checkWorker ()

        desired.Gallery
        |> List.tryFind (fun job -> job.Request = request)
        |> Option.bind ready
        |> Option.bind (fun result -> Result.toOption result.Frame)

    member _.RequestGallery(requests) =
        let same job request = job.Request = request

        if
            not disposed
            && not (
                List.length desired.Gallery = List.length requests
                && List.forall2 same desired.Gallery requests
            )
        then
            let jobs = Collections.Generic.Dictionary<CompanionRenderRequest, RenderJob>()

            for existing in desired.Gallery do
                jobs[existing.Request] <- existing

            let gallery =
                requests
                |> List.map (fun request ->
                    match jobs.TryGetValue request with
                    | true, existing -> existing
                    | _ ->
                        let created = job request
                        jobs.Add(request, created)
                        created)

            publish { desired with Gallery = gallery }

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
                    Stage = None
                    Gallery = []
                }

    member _.NotifyUserActivity() = runner.NotifyUserActivity()

    member private this.PublishFrame
        (width, height, avatar: AvatarInteraction, appearance, pack, workspacePalette: TerminalPalette option, input)
        =
        let preview = workspacePalette.IsNone
        let sameSize = columns = width && rows = height

        if
            not sameSize
            || previewing <> preview
            || Option.map (fun (p: CompanionPack) -> p.Identity) selected
               <> Option.map (fun (p: CompanionPack) -> p.Identity) pack
            || (not preview && image.IsNone)
        then
            image <-
                match workspacePalette, pack with
                | Some palette, Some target ->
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

        let struct (input, value, changed) = runner.Publish(getTimestamp (), input, ignore)

        if not value.Speaking || changed then
            speakingFace <- None

        output <- Some value

        match avatar.display with
        | StageDisplay.Companion mode when canRender width height avatar ->
            if
                desired.Stage
                |> Option.map _.Request
                |> Option.exists (fun request ->
                    not (matchesSelection request)
                    || request.Mode <> mode
                    || request.Color <> avatar.color
                    || request.EmotesEnabled <> options.Emotes)
            then
                clearRequest ()

            schedule input value
        | _ ->
            wakeup.Cancel()
            resetRender ()

    member this.Publish(width, height, avatar: AvatarInteraction, snapshot: ClientSnapshot, palette) =
        let pack =
            if snapshot.preferences.avatar.IsSome then
                None
            else
                this.Resolve snapshot

        this.PublishFrame(
            width,
            height,
            avatar,
            snapshot.preferences.companion,
            pack,
            Some palette,
            DirectorInput.project snapshot
        )

        this.RequestGallery([])

    member this.PublishPreview(width, height, appearance, pack, snapshot) =
        let avatar = AvatarInteraction.createCompanion appearance
        this.PublishFrame(width, height, avatar, appearance, Some pack, None, DirectorInput.project snapshot)
        avatar

    member _.Poke(column, row) = poke image column row

    member _.NextDisplay(mode: CellDisplay) = nextDisplay mode

    member _.CanRenderTile(width, height, appearance: CompanionOptions, pack) =
        not disposed
        && supportsDisplay appearance.Display
        && healthy pack
        && WorkerProtocol.validDimensions width height

    member _.CanPreview(width, height, appearance: CompanionOptions, pack) =
        healthy pack && renderable width height appearance.Display

    member _.CanRenderBackdrop(width, height, avatar) = canRender width height avatar

    member _.RenderBackdrop
        (width, height, avatar: AvatarInteraction, dispatch: ClientAction -> unit, palette: TerminalPalette)
        =
        if backdropAvailable width height avatar then
            takeCompleted ()

        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when backdropAvailable width height avatar ->
            let now = clock.Time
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
                    Color = avatar.color
                    BackdropColor = backdrop
                    ForegroundColor = foreground
                }

            if not disposed then
                let requested = desired.Stage |> Option.map _.Request
                let lipSilent = value.Lip = LipStep.Closed && runner.IsLipSilent now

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
                            Stage = Some(job request)
                        }
                elif image |> Option.exists (fun (rendered, _) -> rendered = request) then
                    readyHits <- readyHits + 1L

            takeCompleted ()

            if backdropAvailable width height avatar then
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

                Some(backdropElement height avatar dispatch draw frame)
            else
                None
        | _ -> None

    member _.LayoutBackdrop(width, height, avatar: AvatarInteraction, dispatch) =
        if backdropAvailable width height avatar then
            Some(backdropElement height avatar dispatch ignore image)
        else
            None

    member _.RenderDiagnostics(avatar: AvatarInteraction, palette: TerminalPalette) =
        let titleCase (key: string) =
            Char.ToUpperInvariant(key[0]).ToString() + key.Substring(1)

        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when avatar.diagnostics && not avatar.uiHidden ->
            [
                sprintf "GALATEA / COMPANION · %s" pack.Id
                sprintf
                    "%s / %s / %s"
                    (titleCase (PoseSlot.key value.Pose))
                    (titleCase (DirectorEmotion.key value.Emotion))
                    (match value.Gaze with
                     | DirectorGaze.Viewer -> "Viewer"
                     | DirectorGaze.Composer -> "Composer"
                     | DirectorGaze.Workspace -> "Workspace"
                     | DirectorGaze.Distant -> "Distant")
                sprintf "%s · cache %d hits / %d misses" (titleCase mode.Key) (cacheHits + readyHits) (cacheMisses)
            ]
            |> List.map (fun line -> [ Ui.span line (TerminalTheme.foreground palette.Muted) ])
            |> Ui.spans Ellipsis
            |> Ui.fixedWidth 60
            |> Ui.fixedHeight 3
            |> Some
        | _ -> None

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(disposal.Value)
