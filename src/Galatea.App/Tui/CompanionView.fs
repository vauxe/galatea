namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal

type private CompanionRenderFailure =
    | GlyphAtlasUnavailable of string
    | PackAssetReadFailed of string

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
    let renderer =
        new CompanionRenderer(64, defaultArg glyphAtlas CompanionEncoder.packagedAtlas)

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
    let mutable wakeup: CancellationTokenSource option = None
    let mutable disposed = false
    let wakeupGate = obj ()
    let mutable faulted = Set.empty
    let mutable charsUnavailable = false
    let mutable renderNotice: string option = None

    let packKey (pack: CompanionPack) = pack.Id, pack.AssetRevision
    let healthy pack = not (faulted.Contains(packKey pack))

    let packInstance (pack: CompanionPack) =
        pack.Id, pack.AssetRevision, pack.RootDirectory

    let packAvailable pack =
        healthy pack
        && (previewing
            || (packs
                |> List.exists (fun candidate -> packInstance candidate = packInstance pack)))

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
            |> Option.exists (fun pack -> packInstance pack = packInstance request.Pack && packAvailable pack))

    let cancelWakeup () =
        lock wakeupGate (fun () ->
            wakeup
            |> Option.iter (fun source ->
                source.Cancel()
                source.Dispose())

            wakeup <- None)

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

    let renderGate = obj ()

    let work =
        Channel.CreateBounded<unit>(BoundedChannelOptions(1, FullMode = BoundedChannelFullMode.DropOldest))

    let cancellation = new CancellationTokenSource()
    let token = cancellation.Token
    let mutable requested: CompanionRenderRequest option = None

    let mutable speakingFace: struct (DirectorEmotion * BlinkPhase * float) option =
        None

    let mutable completed: (CompanionRenderRequest * Result<TerminalFrame.Image, CompanionRenderFailure>) option =
        None

    let mutable idle =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable cacheHits, cacheMisses, readyHits = 0L, 0L, 0L
    do idle.SetResult()

    // One wakeup represents the latest stage request and the current wall, including its alternate poses.
    let mutable pendingStage: CompanionRenderRequest option = None
    let mutable wanted: CompanionRenderRequest list = []

    let mutable gallery: (CompanionRenderRequest * Result<TerminalFrame.Image, CompanionRenderFailure>) list =
        []

    let wake () = work.Writer.TryWrite() |> ignore

    let nextWork () =
        match pendingStage with
        | Some request ->
            pendingStage <- None
            Some(true, request)
        | None ->
            wanted
            |> List.tryFind (fun request -> gallery |> List.exists (fst >> (=) request) |> not)
            |> Option.map (fun request -> false, request)

    let worker =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    try
                        try
                            while not token.IsCancellationRequested do
                                do! work.Reader.ReadAsync token
                                token.ThrowIfCancellationRequested()

                                match lock renderGate nextWork with
                                | None -> ()
                                | Some(stage, request) ->
                                    let rendered =
                                        try
                                            Ok((defaultArg renderFrame renderer.Render) request)
                                        with
                                        | CompanionAtlasUnavailable message -> Error(GlyphAtlasUnavailable message)
                                        | (:? InvalidDataException | :? IOException | :? UnauthorizedAccessException) as error ->
                                            Error(PackAssetReadFailed error.Message)

                                    lock renderGate (fun () ->
                                        cacheHits <- renderer.CacheHits
                                        cacheMisses <- renderer.CacheMisses

                                        if not token.IsCancellationRequested then
                                            if
                                                stage
                                                && (requested
                                                    |> Option.exists (fun current ->
                                                        obj.ReferenceEquals(current, request)))
                                            then
                                                completed <- Some(request, rendered)
                                                idle.TrySetResult() |> ignore
                                                invalidate ()
                                            elif not stage && List.contains request wanted then
                                                gallery <- (request, rendered) :: gallery
                                                invalidate ()

                                            wake ())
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

    let clearRequest () =
        requested <- None
        pendingStage <- None
        completed <- None
        speakingFace <- None
        idle.TrySetResult() |> ignore

    let resetRender () =
        lock renderGate clearRequest
        image <- None

    let reportFailure request problem =
        match problem with
        | GlyphAtlasUnavailable message ->
            charsUnavailable <- true
            renderNotice <- Some message
        | PackAssetReadFailed message ->
            faulted <- faulted.Add(packKey request.Pack)
            renderNotice <- Some($"Companion disabled (%s{request.Pack.Id}): %s{message}")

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
            matchesSelection request
            && request.CellPixelWidth = cellWidth
            && request.CellPixelHeight = cellHeight
            ->
            match result with
            | Ok frame -> image <- Some(request, frame)
            | Error problem ->
                resetRender ()

                reportFailure request problem
                selected <- None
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
        | None -> ()
        | Some deadline ->
            let source = new CancellationTokenSource()
            let token = source.Token
            let timeline = clock.Snapshot
            lock wakeupGate (fun () -> wakeup <- Some source)

            task {
                try
                    let remaining () = deadline - timeline.At(getTimestamp ())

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

        lock renderGate (fun () ->
            for request, result in gallery do
                match result with
                | Error problem when healthy request.Pack && supportsDisplay request.Mode ->
                    reportFailure request problem
                | _ -> ())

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
    member _.CacheHits = lock renderGate (fun () -> cacheHits + readyHits)
    member _.CacheMisses = lock renderGate (fun () -> cacheMisses)

    member _.WakeupScheduled =
        wakeup |> Option.exists (fun source -> not source.IsCancellationRequested)

    member _.Suspend() =
        selected <- None
        cancelWakeup ()
        resetRender ()

    member _.IncludeInstalled(pack) =
        if packs |> List.exists (fun old -> packInstance old = packInstance pack) |> not then
            packs <- pack :: (packs |> List.filter (fun old -> old.Id <> pack.Id))

    member _.SetPacks(catalog) =
        setPacks catalog
        invalidate ()

    member _.WaitForRenderAsync() = lock renderGate (fun () -> idle.Task)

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
        lock renderGate (fun () ->
            gallery
            |> List.tryPick (fun (key, result) -> if key = request then Result.toOption result else None))

    member _.RequestGallery(requests) =
        lock renderGate (fun () ->
            if wanted <> requests then
                wanted <- requests
                gallery <- gallery |> List.filter (fun (key, _) -> List.contains key wanted)
                wake ())

    member _.ConfigureTerminal(capabilities: TerminalCapabilities) =
        let width, height = capabilities.CellPixels |> Option.defaultValue (8, 16)
        cellWidth <- Math.Clamp(width, 1, 128)
        cellHeight <- Math.Clamp(height, 1, 255)

    member _.NotifyUserActivity() = runner.NotifyUserActivity()

    member private this.PublishFrame
        (width, height, avatar: AvatarInteraction, appearance, pack, workspacePalette: TerminalPalette option, input)
        =
        let preview = workspacePalette.IsNone
        let sameSize = columns = width && rows = height

        if
            not sameSize
            || previewing <> preview
            || selected <> pack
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
                                || (packInstance key.Pack = packInstance target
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
            lock renderGate (fun () ->
                if
                    requested
                    |> Option.exists (fun request ->
                        not (matchesSelection request)
                        || request.Mode <> mode
                        || request.Color <> avatar.color
                        || request.EmotesEnabled <> options.Emotes)
                then
                    clearRequest ())

            schedule input value
        | _ ->
            cancelWakeup ()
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

            lock renderGate (fun () ->
                if not disposed then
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
                            && ({ request with
                                    FaceKey = previous.FaceKey
                                    PreviousFaceKey = previous.PreviousFaceKey
                                    DissolveProgress = previous.DissolveProgress
                                }
                                    =
                                    previous)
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

                    if requested <> Some request then
                        completed <- None
                        requested <- Some request

                        if idle.Task.IsCompleted then
                            idle <- TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        pendingStage <- Some request
                        wake ()
                    elif image |> Option.exists (fun (rendered, _) -> rendered = request) then
                        readyHits <- readyHits + 1L)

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
        match selected, output, avatar.display with
        | Some pack, Some value, StageDisplay.Companion mode when avatar.diagnostics && not avatar.uiHidden ->
            [
                sprintf "GALATEA / COMPANION · %s" pack.Id
                sprintf "%A / %A / %A" value.Pose value.Emotion value.Gaze
                sprintf
                    "%A · cache %d hits / %d misses"
                    mode
                    (lock renderGate (fun () -> cacheHits + readyHits))
                    (lock renderGate (fun () -> cacheMisses))
            ]
            |> List.map (fun line -> [ Ui.span line (TerminalTheme.foreground palette.Muted) ])
            |> Ui.spans Ellipsis
            |> Ui.fixedWidth 60
            |> Ui.fixedHeight 3
            |> Some
        | _ -> None

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(disposal.Value)
