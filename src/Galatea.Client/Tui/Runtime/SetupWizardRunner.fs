namespace Galatea.Tui

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading
open System.IO
open System.Net.Http
open System.Net.Sockets
open System.Threading.Tasks
open Galatea.Avatar
open Galatea.Terminal
open SetupWizard

module internal SetupWizardRunner =
    let private preview (companion: CompanionView) columns rows data wizard =
        match wizard.step with
        | Companion _ -> None
        | _ ->
            let layout = SetupWizardView.layout columns rows true

            match SetupWizardView.viewport columns rows layout, SetupWizard.preview data wizard with
            | Some(width, height), Some(options, pack) when companion.CanPreview(width, height, options, pack) ->
                Some(width, height, options, pack)
            | _ -> None

    let view columns rows palette (companion: CompanionView) dispatch (snapshot: ClientSnapshot) wizard =
        let data = snapshot.setupData
        let preview = preview companion columns rows data wizard
        let stageLayout = SetupWizardView.layout columns rows true

        let reserveStage =
            match
                wizard.step,
                data.preferences.avatar,
                data.preferences.companion.Mode,
                SetupWizardView.viewport columns rows stageLayout
            with
            | (Provider _ | Model _), None, (CompanionMode.Auto | CompanionMode.Character _), Some(width, height) ->
                data.packs
                |> List.exists (fun pack -> companion.CanPreview(width, height, data.preferences.companion, pack))
            | _ -> preview.IsSome

        let layout =
            if reserveStage then
                stageLayout
            else
                SetupWizardView.layout columns rows false

        let backdrop =
            preview
            |> Option.map (fun (width, height, _, pack) ->
                companion.RenderBackdrop(width, height, AvatarInteraction.initial, ignore, ignore, palette)
                |> Option.defaultValue Ui.empty
                |> SetupWizardView.stage palette width height pack)

        let tileFrame width height pack silhouette =
            match wizard.step with
            | Companion form when companion.CanRenderTile(width, height, form.options, pack) ->
                companion.GalleryFrame(companion.GalleryRequest(width, height, form.options, pack, silhouette, palette))
                |> Option.orElseWith (fun () ->
                    if silhouette then
                        None
                    else
                        companion.GalleryFrame(
                            companion.GalleryRequest(width, height, form.options, pack, true, palette)
                        ))
            | _ -> None

        SetupWizardView.renderWithGallery tileFrame data palette dispatch wizard columns rows layout backdrop
        |> TerminalTheme.canvas false palette

    let prepare columns rows palette (companion: CompanionView) performance (snapshot: ClientSnapshot) wizard =
        let data = snapshot.setupData

        match preview companion columns rows data wizard with
        | Some(width, height, options, pack) ->
            companion.Publish(width, height, options, Some pack, palette, true, performance)
        | None -> companion.Suspend()

        let requests =
            match wizard.step with
            | Companion form when SetupWizardView.layout columns rows false <> SetupWizardView.Tiny ->
                let slots =
                    SetupRosterView.gallerySlots data palette wizard form columns rows
                    |> List.filter (fun (width, height, pack, _) ->
                        companion.CanRenderTile(width, height, form.options, pack))

                let alternate =
                    match form.activity with
                    | Idle -> true
                    | Downloading _ -> SetupRosterView.geometry columns rows <> SetupRosterView.Compact
                    | _ -> false

                [
                    for invert in
                        [
                            false
                            if alternate then
                                true
                        ] do
                        for width, height, pack, silhouette in slots do
                            yield
                                companion.GalleryRequest(
                                    width,
                                    height,
                                    form.options,
                                    pack,
                                    silhouette <> invert,
                                    palette
                                )
                ]
            | _ when wizard.attached ->
                SetupWizard.preview data wizard
                |> Option.filter (fun (options, pack) -> companion.CanPreview(columns, rows, options, pack))
                |> Option.map (fun (options, pack) ->
                    { companion.GalleryRequest(columns, rows, options, pack, false, palette) with
                        FitCanvas = false
                    })
                |> Option.toList
            | _ -> []

        companion.RequestGallery requests

    let failure effect reason =
        match effect with
        | Effect.Load id -> Msg.SettingsLoaded(id, Error reason)
        | Effect.CheckSandbox -> Msg.OperationNotice reason
        | Effect.DiscoverPacks id -> Msg.PackScanFailed(id, reason)
        | Effect.CheckRegistration(id, _)
        | Effect.Login(id, _, _, _)
        | Effect.CancelLogin id -> Msg.RegistrationFailed(id, reason)
        | Effect.DiscoverModels(id, _)
        | Effect.CancelModelDiscovery id -> Msg.ModelsLoaded(id, Error reason)
        | Effect.Copy(id, _) -> Msg.CopyFinished(id, Error reason)
        | Effect.WriteKey(id, _, _) -> Msg.KeyWritten(id, Error reason)
        | Effect.Save(id, _, _, _) -> Msg.Saved(id, Error(SaveFailure.Uncertain reason), None)
        | Effect.Download(id, _)
        | Effect.CancelDownload id -> Msg.DownloadFinished(id, Error reason)
        | Effect.SaveCompanion(id, _, _) -> Msg.CompanionSaved(id, Error reason)

    let private recover effect (lifetime: CancellationToken) action =
        task {
            try
                return! action ()
            with
            | :? OperationCanceledException when not lifetime.IsCancellationRequested ->
                return failure effect "The operation timed out. Please retry."
            | (:? IOException | :? InvalidDataException | :? Text.DecoderFallbackException | :? NotSupportedException | :? ObjectDisposedException | :? UnauthorizedAccessException | :? SocketException | :? HttpRequestException | :? TimeoutException) as error ->
                return failure effect error.Message
        }

    type Worker
        (
            services: Services,
            postAsync: (unit -> unit) -> CancellationToken -> Task<unit>,
            tryPost: (unit -> unit) -> bool,
            enqueueCopy: string -> CancellationToken -> Task<Result<ClipboardDelivery, string>>,
            track: Task -> unit,
            lifetime: CancellationToken,
            preferenceWriter: ClientPreferences.Writer
        ) =
        let operations =
            ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal)

        let cancel (id: Guid) =
            match operations.TryRemove(id.ToString("N")) with
            | true, signal ->
                use signal = signal
                signal.Cancel()
            | _ -> ()

        let startWork dispatch effect action =
            Task.Run(
                Func<Task>(fun () ->
                    task {
                        try
                            let! message = recover effect lifetime action
                            do! postAsync (fun () -> dispatch message) lifetime
                        with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                            ()
                    })
            )

        let work dispatch effect action =
            startWork dispatch effect action |> track

        let cancellable dispatch effect (id: Guid) action =
            let key = id.ToString("N")
            // Removing the signal claims its disposal. The worker owns a separate
            // linked source so its token stays usable until the operation returns.
            let signal = new CancellationTokenSource()
            let source = CancellationTokenSource.CreateLinkedTokenSource(lifetime, signal.Token)

            if not (operations.TryAdd(key, signal)) then
                source.Dispose()
                signal.Dispose()
                invalidArg "id" "A setup operation with this ID is already active."

            work dispatch effect (fun () ->
                task {
                    use source = source

                    try
                        return! action source.Token
                    finally
                        if operations.TryRemove(KeyValuePair(key, signal)) then
                            signal.Dispose()
                })

        member _.Run(effect, dispatch) =
            let work action = work dispatch effect action
            let cancellable id action = cancellable dispatch effect id action

            match effect with
            | Effect.Load id ->
                work (fun () ->
                    task {
                        let! result = services.settings lifetime
                        return Msg.SettingsLoaded(id, result)
                    })
            | Effect.CheckSandbox -> work (fun () -> Task.FromResult(Msg.SandboxChecked(services.sandboxHint ())))
            | Effect.DiscoverPacks id ->
                work (fun () ->
                    let packs, diagnostics = services.companionPacks ()
                    Task.FromResult(Msg.PacksDiscovered(id, packs, diagnostics)))
            | Effect.CheckRegistration(id, path) ->
                work (fun () -> Task.FromResult(Msg.RegistrationChecked(id, services.chatGptStatus path)))
            | Effect.Login(id, path, consent, configuredPaths) ->
                cancellable id (fun token ->
                    let onPrompt prompt =
                        task {
                            try
                                do! postAsync (fun () -> dispatch (Msg.LoginPromptReady(id, prompt))) token
                            with :? OperationCanceledException when
                                token.IsCancellationRequested || lifetime.IsCancellationRequested ->
                                ()
                        }
                        |> track

                    task {
                        try
                            token.ThrowIfCancellationRequested()
                            let! result = services.chatGptLogin onPrompt path consent configuredPaths token
                            return Msg.LoginFinished(id, services.chatGptStatus path, result)
                        with :? OperationCanceledException when
                            token.IsCancellationRequested && not lifetime.IsCancellationRequested ->
                            return Msg.LoginFinished(id, services.chatGptStatus path, LoginOutcome.Cancelled)
                    })
            | Effect.CancelLogin id -> cancel id
            | Effect.Copy(id, text) ->
                let copy = enqueueCopy text lifetime

                work (fun () ->
                    task {
                        let! result = copy
                        return Msg.CopyFinished(id, result)
                    })
            | Effect.DiscoverModels(id, source) ->
                cancellable id (fun token ->
                    task {
                        let! result = services.models source token
                        return Msg.ModelsLoaded(id, result)
                    })
            | Effect.CancelModelDiscovery id -> cancel id
            | Effect.WriteKey(id, provider, secret) ->
                work (fun () -> Task.FromResult(Msg.KeyWritten(id, services.writeKey provider secret)))
            | Effect.Save(id, version, sections, pendingKey) ->
                work (fun () ->
                    task {
                        let! result = services.save version sections lifetime

                        let cleanupNote =
                            match pendingKey, result with
                            | Some path, Error refusal when discardPendingKey path refusal ->
                                match services.discardKey path with
                                | Ok() -> None
                                | Error reason ->
                                    Some $"Remove the retained API key file manually: %s{path}. %s{reason}"
                            | _ -> None

                        return Msg.Saved(id, result, cleanupNote)
                    })
            | Effect.Download(id, release) ->
                cancellable id (fun token ->
                    let progress value =
                        token.ThrowIfCancellationRequested()
                        tryPost (fun () -> dispatch (Msg.DownloadProgress(id, value))) |> ignore

                    task {
                        try
                            token.ThrowIfCancellationRequested()
                            let! result = services.install release progress token
                            return Msg.DownloadFinished(id, result)
                        with :? OperationCanceledException when token.IsCancellationRequested ->
                            return Msg.DownloadFinished(id, Error "Download cancelled.")
                    })
            | Effect.CancelDownload id -> cancel id
            | Effect.SaveCompanion(id, baseline, options) ->
                let deliver result =
                    task {
                        try
                            do! postAsync (fun () -> dispatch (Msg.CompanionSaved(id, result))) lifetime
                        with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                            ()
                    }

                preferenceWriter.Enqueue((fun () -> services.saveCompanion baseline options), deliver)
                |> track

    let runWith attach (device: ITerminalDevice) services preferencesPath preferences cancellation =
        task {
            use lifetime =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

            let themes =
                VsCodeTheme.directory preferencesPath
                |> VsCodeTheme.discover
                |> fst
                |> VsCodeTheme.catalog

            let mutable snapshot =
                { ClientState.create "" "setup" with
                    preferences = preferences
                }

            let initial, effects = SetupWizard.start false snapshot.setupData
            let mutable wizard = initial
            let mutable finished = false
            let mutable palette = TerminalTheme.createForBackground None

            let ready =
                TaskCompletionSource<UiApp>(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable report: string option = None
            let workers = ConcurrentDictionary<Task, byte>()

            let track (work: Task) =
                if workers.TryAdd(work, 0uy) then
                    work.ContinueWith(
                        Action<Task>(fun finished -> workers.TryRemove finished |> ignore),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously
                        ||| TaskContinuationOptions.NotOnFaulted,
                        TaskScheduler.Default
                    )
                    |> ignore

            let invalidate () =
                if ready.Task.IsCompletedSuccessfully then
                    ready.Task.Result.Invalidate()

            let companion = new CompanionView(invalidate)
            let director = AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)
            let preferenceWriter = new ClientPreferences.Writer()
            let environment = TerminalCapabilities.environment device None

            let clipboardWriter =
                new ClientClipboard.ClipboardWriter(
                    (fun text token ->
                        ClientClipboard.copyText environment ready.Task.Result.ClipboardWriter text token),
                    lifetime.Token
                )

            let worker =
                Worker(
                    services,
                    (fun action token ->
                        task {
                            let! ui = ready.Task.WaitAsync token
                            let! _ = ui.PostAsync(action, token)
                            return ()
                        }),
                    (fun action -> ready.Task.IsCompletedSuccessfully && ready.Task.Result.TryPost action),
                    (fun text token -> clipboardWriter.Write(text, token)),
                    track,
                    lifetime.Token,
                    preferenceWriter
                )

            let createDispatcher () =
                let rec dispatch message =
                    if not finished then
                        let old = wizard
                        let next, data, work, outcome = SetupWizard.update snapshot.setupData message wizard
                        wizard <- next

                        snapshot <-
                            { snapshot with
                                conversationDefaults = data.settings
                                preferences = data.preferences
                                companionPacks = data.packs
                                setupModels = data.models
                            }

                        match outcome with
                        | Continue -> ()
                        | ModelSaved(settings, provider, model, _, restart) ->
                            report <-
                                Some(
                                    $"Model saved · %s{provider}/%s{model}."
                                    + (settings.provider_readiness.TryFind provider
                                       |> Option.map (fun ready -> " " + ready.status + ".")
                                       |> Option.defaultValue "")
                                    + (if restart then
                                           " If the host used the previous ChatGPT account, restart it to use the new account."
                                       else
                                           "")
                                )

                            finished <- true
                        | PreferencesSaved _ -> ()
                        | CredentialClosed _
                        | Cancel -> finished <- true

                        let ui = ready.Task.Result

                        if finished then
                            ui.Stop()
                        else
                            SetupWizard.focusAfter snapshot.setupData (Some message) (Some old) next
                            |> Option.iter ui.Focus

                            for effect in work do
                                worker.Run(effect, dispatch)

                            ui.Invalidate()

                dispatch

            let dispatch = createDispatcher ()

            let ui =
                UiApp(
                    device,
                    (fun () ->
                        let struct (columns, rows) = device.Size

                        {
                            Element = view columns rows palette companion dispatch snapshot wizard
                            Theme = TerminalTheme.theme palette
                            SelectionStyle = TerminalTheme.selectionStyle palette
                            LayoutPrepared = ignore
                        }),
                    onCopyFrameText = (Msg.CopyFrameText >> dispatch),
                    pointerScope = (fun () -> SetupWizard.pointerScope wizard),
                    capabilitiesChanged =
                        (fun capabilities ->
                            palette <- TerminalTheme.resolveWith themes snapshot.preferences.theme capabilities
                            companion.ConfigureTerminal capabilities),
                    userActivity = director.NotifyUserActivity,
                    beforeFrame =
                        (fun () ->
                            companion.BeforeFrame() |> Option.iter (Msg.OperationNotice >> dispatch)
                            let struct (columns, rows) = device.Size

                            let performance =
                                director.Publish(DirectorInput.project { snapshot with setup = Some wizard })

                            prepare columns rows palette companion performance snapshot wizard
                            true),
                    frameCommitted = snd attach
                )

            ready.SetResult ui

            let! result =
                task {
                    try
                        fst attach ui
                        let running = ui.RunAsync lifetime.Token

                        for effect in effects do
                            worker.Run(effect, dispatch)

                        do! running
                        return Ok report
                    with
                    | :? OperationCanceledException when lifetime.IsCancellationRequested -> return Ok report
                    // boundary: Release setup workers and the renderer before returning a terminal failure.
                    | failure -> return Error failure
                }

            finished <- true
            let mutable outcome = result

            let join (work: unit -> Task) =
                task {
                    try
                        do! work ()
                    with
                    | :? OperationCanceledException -> ()
                    // boundary: Drain all setup resources while preserving the terminal failure.
                    | failure when Result.isOk outcome -> outcome <- Error failure
                    | _ -> ()
                }

            do! join lifetime.CancelAsync
            do! join clipboardWriter.Close
            do! join preferenceWriter.Close

            while not workers.IsEmpty do
                for work in workers.Keys do
                    do! join (fun () -> work)
                    workers.TryRemove work |> ignore

            do! join (fun () -> (companion :> IAsyncDisposable).DisposeAsync().AsTask())
            return outcome
        }

    let run device services preferencesPath preferences cancellation =
        runWith (ignore, ignore) device services preferencesPath preferences cancellation
