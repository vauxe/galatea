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
    let preview (companion: CompanionView) columns rows data wizard =
        match wizard.step with
        | Companion _ -> None
        | _ ->
            let layout = SetupWizardView.layout columns rows true

            match SetupWizardView.viewport columns rows layout, SetupWizard.preview data wizard with
            | Some(width, height), Some(options, pack) when companion.CanPreview(width, height, pack) ->
                Some(width, height, options, pack)
            | _ -> None

    let view scope columns rows palette (companion: CompanionView) dispatch (data: Data) wizard =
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
                |> List.exists (fun pack -> companion.CanPreview(width, height, pack))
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
            | Companion form when companion.CanRenderTile(width, height, pack) ->
                let frame silhouette =
                    companion.GalleryFrame(
                        companion.GalleryRequest(width, height, form.options, pack, silhouette, palette)
                    )

                frame silhouette
                |> Option.orElseWith (fun () -> if silhouette then None else frame true)
            | _ -> None

        SetupWizardView.renderWithGallery scope tileFrame data palette dispatch wizard columns rows layout backdrop
        |> TerminalTheme.canvas false palette

    let prepare columns rows palette (companion: CompanionView) performance (data: Data) wizard =
        match preview companion columns rows data wizard with
        | Some(width, height, options, pack) ->
            companion.Publish(width, height, options, Some pack, palette, true, performance)
        | None -> companion.Suspend()

        let requests =
            match wizard.step with
            | Companion form when SetupWizardView.layout columns rows false <> SetupWizardView.Tiny ->
                let slots =
                    SetupRosterView.gallerySlots data palette wizard form columns rows
                    |> List.filter (fun (width, height, pack, _) -> companion.CanRenderTile(width, height, pack))

                [
                    for invert in [ false; true ] do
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
            | _ ->
                SetupWizard.preview data wizard
                |> Option.filter (fun (_, pack) -> companion.CanPreview(columns, rows, pack))
                |> Option.map (fun (options, pack) ->
                    { companion.GalleryRequest(columns, rows, options, pack, false, palette) with
                        FitCanvas = false
                    })
                |> Option.toList

        companion.RequestGallery requests

    let failure effect reason =
        match effect with
        | Effect.Load id -> Msg.SettingsLoaded(id, Error reason)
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

        let cancel (id: string) =
            match operations.TryRemove id with
            | true, signal ->
                use signal = signal
                signal.Cancel()
            | _ -> ()

        let work dispatch effect action =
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
            |> track

        let cancellable dispatch effect key action =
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

        let reply message (operation: Task<_>) =
            task {
                let! result = operation
                return message result
            }

        member _.Run(effect, dispatch) =
            let work action = work dispatch effect action
            let cancellable = cancellable dispatch effect
            let guidKey (id: Guid) = id.ToString("N")

            match effect with
            | Effect.Load id ->
                work (fun () -> reply (fun result -> Msg.SettingsLoaded(id, result)) (services.settings lifetime))
            | Effect.DiscoverPacks id ->
                work (fun () ->
                    let packs, diagnostics = services.companionPacks ()
                    Task.FromResult(Msg.PacksDiscovered(id, packs, diagnostics)))
            | Effect.CheckRegistration(id, path) ->
                work (fun () -> Task.FromResult(Msg.RegistrationChecked(id, services.chatGptStatus path)))
            | Effect.Login(id, path, consent, configuredPaths) ->
                cancellable (guidKey id) (fun token ->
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
            | Effect.CancelLogin id -> cancel (guidKey id)
            | Effect.Copy(id, text) ->
                let copy = enqueueCopy text lifetime
                work (fun () -> reply (fun result -> Msg.CopyFinished(id, result)) copy)
            | Effect.DiscoverModels(id, source) ->
                cancellable id (fun token ->
                    reply (fun result -> Msg.ModelsLoaded(id, result)) (services.models source token))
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
                cancellable (guidKey id) (fun token ->
                    let progress (value: CompanionDownloadProgress) =
                        token.ThrowIfCancellationRequested()

                        tryPost (fun () -> dispatch (Msg.DownloadProgress(id, value.DownloadedBytes)))
                        |> ignore

                    task {
                        try
                            token.ThrowIfCancellationRequested()
                            let! result = services.install release progress token
                            return Msg.DownloadFinished(id, result)
                        with :? OperationCanceledException when token.IsCancellationRequested ->
                            return Msg.DownloadFinished(id, Error "Download cancelled.")
                    })
            | Effect.CancelDownload id -> cancel (guidKey id)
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
