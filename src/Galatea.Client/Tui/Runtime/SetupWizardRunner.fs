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
    let view deviceSize palette (companion: CompanionView) drawing dispatch snapshot wizard =
        let struct (columns, rows) = deviceSize

        let roster =
            match wizard.step with
            | Companion _ -> true
            | _ -> false

        let preview = if roster then None else SetupWizard.preview wizard
        let stageLayout = SetupWizardView.layout columns rows true
        let viewport = SetupWizardView.viewport columns rows stageLayout

        let backdrop =
            match viewport, preview with
            | Some(width, height), Some(options, pack) when companion.CanPreview(width, height, options, pack) ->
                let content =
                    if drawing then
                        let avatar = companion.PublishPreview(width, height, options, pack, snapshot)
                        companion.RenderBackdrop(width, height, avatar, ignore, palette)
                    else
                        Some Ui.empty

                content |> Option.map (SetupWizardView.stage palette width height pack)
            | _ ->
                if drawing then
                    companion.Suspend()

                None

        let reserveStage =
            match wizard.step, wizard.preferences.avatar, wizard.preferences.companion.Mode, viewport with
            | Provider _, None, (CompanionMode.Auto | CompanionMode.Character _), Some(width, height) ->
                wizard.packs
                |> List.exists (fun pack -> companion.CanPreview(width, height, wizard.preferences.companion, pack))
            | _ -> backdrop.IsSome

        let layout =
            if reserveStage then
                stageLayout
            else
                SetupWizardView.layout columns rows false

        let frames = ResizeArray<_>()
        let alternates = ResizeArray<_>()

        let tileFrame width height pack silhouette =
            match wizard.step with
            | Companion form when drawing && companion.CanRenderTile(width, height, form.options, pack) ->
                let request =
                    companion.GalleryRequest(width, height, form.options, pack, silhouette, palette)

                frames.Add request

                match form.activity with
                | Idle
                | Downloading _ when SetupRosterView.geometry columns rows <> SetupRosterView.Compact ->
                    alternates.Add(companion.GalleryRequest(width, height, form.options, pack, not silhouette, palette))
                | _ -> ()

                companion.GalleryFrame request
                |> Option.orElseWith (fun () ->
                    if silhouette then
                        None
                    else
                        companion.GalleryFrame(
                            companion.GalleryRequest(width, height, form.options, pack, true, palette)
                        ))
            | _ -> None

        let screen =
            SetupWizardView.renderWithGallery tileFrame palette dispatch wizard columns rows layout backdrop

        if drawing then
            match wizard.step, preview with
            | (Provider _ | Credential _ | Model _), Some(options, pack) when
                wizard.attached && companion.CanPreview(columns, rows, options, pack)
                ->
                frames.Add(
                    { companion.GalleryRequest(columns, rows, options, pack, false, palette) with
                        FitCanvas = false
                    }
                )
            | _ -> ()

            companion.RequestGallery(List.ofSeq frames @ List.ofSeq alternates)

        screen |> TerminalTheme.canvas false palette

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
            dispatch: Msg -> unit,
            track: Task -> unit,
            lifetime: CancellationToken,
            ?preferenceWriter: ClientPreferences.Writer
        ) =
        let operations =
            ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal)

        let preferenceWriter = defaultArg preferenceWriter (ClientPreferences.Writer())

        let cancel (id: Guid) =
            match operations.TryRemove(id.ToString("N")) with
            | true, signal ->
                use signal = signal
                signal.Cancel()
            | _ -> ()

        let startWork effect action =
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

        let work effect action = startWork effect action |> track

        let cancellable effect (id: Guid) action =
            let key = id.ToString("N")
            // Removing the signal claims its disposal. The worker owns a separate
            // linked source so its token stays usable until the operation returns.
            let signal = new CancellationTokenSource()
            let source = CancellationTokenSource.CreateLinkedTokenSource(lifetime, signal.Token)

            if not (operations.TryAdd(key, signal)) then
                source.Dispose()
                signal.Dispose()
                invalidArg "id" "A setup operation with this ID is already active."

            work effect (fun () ->
                task {
                    use source = source

                    try
                        return! action source.Token
                    finally
                        if operations.TryRemove(KeyValuePair(key, signal)) then
                            signal.Dispose()
                })

        member _.Run(effect) =
            let work action = work effect action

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
                cancellable effect id (fun token ->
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
                cancellable effect id (fun token ->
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
                cancellable effect id (fun token ->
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

                preferenceWriter.EnqueueAsync((fun () -> services.saveCompanion baseline options), deliver)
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

            let initial, effects = SetupWizard.start false preferences None
            let mutable wizard = initial
            let mutable finished = false
            let mutable dispatch = ignore
            let mutable palette = TerminalTheme.createForBackground None
            let mutable invalidate = ignore
            let mutable report: string option = None
            let snapshot = ClientState.create "" "setup"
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

            use companion =
                new CompanionView(None, (fun () -> invalidate ()), discoverOnCreate = false)

            let render drawing () =
                let projection = { snapshot with setup = Some wizard }
                view device.Size palette companion drawing dispatch projection wizard

            let ui =
                UiApp(
                    device,
                    render false,
                    frameView = render true,
                    onCopyFrameText = (fun text -> dispatch (Msg.CopyFrameText text)),
                    pointerScope = (fun () -> SetupWizard.pointerScope wizard),
                    themeFor =
                        (fun capabilities ->
                            palette <- TerminalTheme.resolveWith themes preferences.theme capabilities
                            companion.ConfigureTerminal capabilities
                            TerminalTheme.theme palette)
                )

            ui.SelectionStyle <- fun style -> TerminalTheme.selectionStyle palette style
            invalidate <- ui.Invalidate
            ui.UserActivity <- companion.NotifyUserActivity
            ui.BeforeFrame <- fun () -> companion.BeforeFrame() |> ignore

            let worker =
                Worker(
                    services,
                    (fun action token ->
                        task {
                            let! _ = ui.PostAsync(action, token)
                            return ()
                        }),
                    ui.TryPost,
                    ClientClipboard.orderedWrites (fun text token ->
                        ClientClipboard.copyText
                            (TerminalCapabilities.environment device None)
                            ui.ClipboardWriter
                            text
                            token),
                    (fun message -> dispatch message),
                    track,
                    lifetime.Token
                )

            dispatch <-
                fun message ->
                    if not finished then
                        let old = wizard
                        let next, work, outcome = SetupWizard.update message wizard
                        wizard <- next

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

                        if finished then
                            ui.Stop()
                        else
                            SetupWizard.focusAfter (Some message) (Some old) next |> Option.iter ui.Focus
                            List.iter worker.Run work
                            ui.Invalidate()

            let! result =
                task {
                    try
                        attach ui
                        let running = ui.RunAsync lifetime.Token

                        for effect in effects do
                            worker.Run effect

                        do! running
                        return Ok report
                    // boundary: Release setup workers and the renderer before returning a terminal failure.
                    with failure ->
                        return Error failure
                }

            do! lifetime.CancelAsync()

            do! Task.WhenAll(workers.Keys)

            return result
        }

    let run device services preferencesPath preferences cancellation =
        runWith ignore device services preferencesPath preferences cancellation
