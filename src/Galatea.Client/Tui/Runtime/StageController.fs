namespace Galatea.Tui

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Avatar
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

module internal StageController =
    type internal CatalogDiscovery<'catalog>
        (
            discover: unit -> 'catalog,
            enqueue: (unit -> unit) -> Task<unit>,
            apply: 'catalog -> unit,
            cancellation: CancellationToken
        ) =
        let work =
            Channel.CreateBounded<int64>(BoundedChannelOptions(1, FullMode = BoundedChannelFullMode.DropOldest))

        let mutable version = 0L

        let worker =
            Task.Run(
                Func<Task>(fun () ->
                    task {
                        try
                            while not cancellation.IsCancellationRequested do
                                let! current = work.Reader.ReadAsync cancellation
                                let catalog = discover ()

                                do!
                                    enqueue (fun () ->
                                        if
                                            not cancellation.IsCancellationRequested
                                            && current = Interlocked.Read(&version)
                                        then
                                            apply catalog)
                        with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                            ()
                    })
            )

        member _.Reload() =
            work.Writer.TryWrite(Interlocked.Increment(&version)) |> ignore

        member _.Completion = worker

    type Stage
        (
            device: ITerminalDevice,
            preferencesPath: string option,
            invalidate: unit -> unit,
            enqueue: (unit -> unit) -> Task<unit>,
            post: ClientEvent -> unit,
            createAvatar: AvatarOptions -> (unit -> unit) -> AvatarView,
            companionGlyphAtlas: Lazy<GlyphFitter.Template array> option,
            cancellation: CancellationToken
        ) =
        let act action = post (ClientEvent.Act action)
        let mutable avatar: (AvatarView * AvatarOptions) option = None
        let mutable terminalCapabilities: TerminalCapabilities option = None
        let retirements = ResizeArray<Task>()

        let trackRetirement (work: Task) =
            retirements.RemoveAll(fun task -> task.IsCompletedSuccessfully || task.IsCanceled)
            |> ignore

            retirements.Add work

        let mutable palette = TerminalTheme.createForBackground None

        let companionsDirectory =
            preferencesPath
            |> Option.map (fun path -> Path.Combine(Path.GetDirectoryName path |> nonNull, "companions"))

        let companion =
            new CompanionView(
                companionsDirectory,
                invalidate,
                discoverOnCreate = false,
                ?glyphAtlas = companionGlyphAtlas
            )

        let mutable companionDiscoveryProgress: ClientProgress option = None

        let mutable paletteKey = ValueNone

        let mutable lifted =
            lazy
                ({ TerminalTheme.avatarPalette with
                    CursorColor = palette.CursorColor
                    SelectionTint = palette.SelectionTint
                    Surface = palette.Surface
                })

        let mutable lastCatalog = Map.empty

        let activeData (catalog: Map<string, VsCodeTheme.CustomTheme>) =
            function
            | ClientTheme.Custom id -> catalog.TryFind id |> Option.map _.Data
            | _ -> None

        let refreshPalette catalog theme =
            match terminalCapabilities, paletteKey with
            | Some caps, ValueSome(struct (cachedTheme, cachedCaps, data)) when
                theme = cachedTheme
                && (obj.ReferenceEquals(caps, cachedCaps) || caps = cachedCaps)
                && (obj.ReferenceEquals(catalog, lastCatalog) || activeData catalog theme = data)
                ->
                lastCatalog <- catalog
            | Some caps, _ ->
                palette <- TerminalTheme.resolveWith catalog theme caps
                lastCatalog <- catalog
                paletteKey <- ValueSome(struct (theme, caps, activeData catalog theme))

                lifted <-
                    lazy
                        (if palette.RecessedWell <> Color.Default then
                             TerminalTheme.overBackdrop palette
                         elif caps.Output.ColorDepth = Palette16 then
                             TerminalTheme.ansi16WithBackdrop TerminalTheme.avatarPalette
                         else
                             { TerminalTheme.avatarPalette with
                                 CursorColor = palette.CursorColor
                                 SelectionTint = palette.SelectionTint
                                 Surface = palette.Surface
                             })
            | _ -> ()

        let stagePalette backdropActive =
            if backdropActive then lifted.Value else palette

        let framePalette (state: ClientSnapshot) =
            let struct (columns, lines) = device.Size

            let backdropActive =
                if state.preferences.avatar.IsSome then
                    state.interaction.avatar.IsSome
                    && TerminalLayout.pmxBackdropActive columns lines
                else
                    state.interaction.avatar
                    |> Option.exists (fun interaction -> companion.CanRenderBackdrop(columns, lines, interaction))

            stagePalette backdropActive

        let takeAvatar () =
            let current = avatar
            avatar <- None
            current |> Option.map (fun (view, _) -> view :> IDisposable)

        let clearAvatar () =
            let previous = takeAvatar ()

            previous
            |> Option.iter (fun old ->
                let running =
                    Task.Run(
                        Func<Task>(fun () ->
                            task {
                                try
                                    old.Dispose()
                                // boundary: Background avatar disposal reports cleanup failures to the UI loop.
                                with error ->
                                    do!
                                        enqueue (fun () ->
                                            act (
                                                ClientAction.Notice(
                                                    "Avatar renderer cleanup failed: " + error.Message
                                                )
                                            ))
                            })
                    )

                trackRetirement running)

        let publishWorkspace (state: ClientSnapshot) =
            refreshPalette state.customThemes (ClientState.displayedTheme state)

            match avatar, state.interaction.avatar with
            | Some(value, _), Some interaction ->
                let struct (columns, lines) = device.Size

                value.Publish(columns, lines, interaction, state, framePalette state, scrimsFollow = true)
            | _ -> ()

            let resolved = companion.Resolve state |> Option.map _.Id

            if state.companionCharacter <> resolved then
                post (ClientEvent.CompanionResolved resolved)

            match state.interaction.avatar with
            | Some stage when not stage.uiHidden ->
                match stage.display with
                | StageDisplay.Pmx _ when avatar.IsNone -> act ClientAction.ClearStage
                | StageDisplay.Companion _ when resolved.IsNone -> act ClientAction.ClearStage
                | _ -> ()
            | _ -> ()

            if state.preferences.avatar.IsSome then
                companion.RequestGallery([])
                companion.Suspend()
            else
                if resolved.IsSome && state.interaction.avatar.IsNone then
                    act (ClientAction.EnableCompanion state.preferences.companion)

                match state.interaction.avatar with
                | Some interaction ->
                    let struct (columns, lines) = device.Size
                    companion.Publish(columns, lines, interaction, state, stagePalette true)
                | None ->
                    companion.RequestGallery([])
                    companion.Suspend()

        let publish state =
            if state.setup.IsNone then
                publishWorkspace state

        let themeDirectory = VsCodeTheme.directory preferencesPath

        let themeDiscovery =
            CatalogDiscovery(
                (fun () -> VsCodeTheme.discover themeDirectory),
                enqueue,
                ClientEvent.ThemesDiscovered >> post,
                cancellation
            )

        let companionDiscovery =
            CatalogDiscovery(
                (fun () ->
                    companionsDirectory
                    |> Option.map (CompanionCatalog.discover cancellation)
                    |> Option.defaultValue ([], [])),
                enqueue,
                (fun catalog ->
                    companion.SetPacks catalog
                    post (ClientEvent.CompanionPacksDiscovered(companion.Packs |> List.map _.Id))),
                cancellation
            )

        let applyAvatar (nextOptions: AvatarOptions option) =
            match nextOptions with
            | None -> clearAvatar ()
            | Some options ->
                match avatar with
                | Some(view, current) when current.Model = options.Model ->
                    avatar <- Some(view, options)
                    act (ClientAction.Avatar(AvatarAction.ApplyOptions(current, options, terminalCapabilities)))
                | _ ->
                    clearAvatar ()

                    let created =
                        try
                            Some(createAvatar options invalidate)
                        // boundary: Optional avatar initialization failure disables presentation without ending the client.
                        with error ->
                            act (ClientAction.DisableAvatar("Avatar disabled: " + error.Message))
                            None

                    created
                    |> Option.iter (fun view ->
                        let options = view.Options
                        avatar <- Some(view, options)
                        terminalCapabilities |> Option.iter view.ConfigureTerminal
                        act (ClientAction.EnableAvatar options)

                        terminalCapabilities
                        |> Option.iter (fun caps ->
                            act (ClientAction.Avatar(AvatarInteraction.configureGraphics options caps)))

                        view.Start())

        member _.Reload() = companionDiscovery.Reload()
        member _.ReloadThemes() = themeDiscovery.Reload()

        member _.Publish(state) = publish state

        member _.ApplyAvatar(options) = applyAvatar options

        member _.RefreshAvatarOptions(options) =
            avatar <- avatar |> Option.map (fun (view, _) -> view, options)

        member _.Pan(state: ClientSnapshot, width, height, dx, dy) =
            match avatar, state.interaction.avatar with
            | Some(view, _), Some interaction ->
                let camera = AvatarInteraction.applyToScene interaction Scene.initial
                act (ClientAction.Avatar(AvatarAction.SetPan(view.Pan(width, height, dx, dy, camera))))
            | _ -> ()

        member _.ConfigureTerminal(state, capabilities) =
            let graphicsChanged =
                terminalCapabilities
                |> Option.forall (fun previous -> AvatarInteraction.graphicsCapabilitiesChanged previous capabilities)

            terminalCapabilities <- Some capabilities
            refreshPalette state.customThemes (ClientState.displayedTheme state)
            companion.ConfigureTerminal capabilities

            match avatar with
            | Some(value, opts) ->
                value.ConfigureTerminal capabilities

                if graphicsChanged then
                    act (ClientAction.Avatar(AvatarInteraction.configureGraphics opts capabilities))
            | None -> ()

            TerminalTheme.theme (framePalette state)

        member _.PrepareSetup(drawing, dispatch, state, (wizard: SetupWizard.Model)) =
            refreshPalette state.customThemes wizard.preferences.theme
            let preview = SetupWizard.preview wizard

            if drawing then
                preview |> Option.iter (snd >> companion.IncludeInstalled)

            let active =
                match wizard.step with
                | SetupWizard.Companion _ -> SetupWizard.hasRelease wizard
                | _ ->
                    let struct (columns, rows) = device.Size

                    preview
                    |> Option.exists (fun (options, pack) -> companion.CanPreview(columns, rows, options, pack))

            let current =
                if active then
                    { lifted.Value with
                        Background = palette.Background
                    }
                else
                    palette

            current, SetupWizardRunner.view device.Size current companion drawing dispatch state wizard

        member _.PrepareFrame(state: ClientSnapshot, drawing) =
            refreshPalette state.customThemes (ClientState.displayedTheme state)
            let struct (columns, lines) = device.Size
            let stagePalette = framePalette state

            let companionBackdrop =
                match state.preferences.avatar, state.interaction.avatar with
                | None, Some interaction ->
                    (if drawing then
                         companion.RenderBackdrop(columns, lines, interaction, act, stagePalette)
                     else
                         companion.LayoutBackdrop(columns, lines, interaction, act))
                    |> Option.map (fun backdrop -> backdrop, companion.RenderDiagnostics(interaction, stagePalette))
                | _ -> None

            let framePalette =
                if state.preferences.avatar.IsSome || companionBackdrop.IsSome then
                    stagePalette
                else
                    palette

            let renderAvatar =
                avatar
                |> Option.map (fun (view, _) width height interaction ->
                    Some(
                        view.RenderBackdrop(width, height, interaction, act, framePalette),
                        view.RenderDiagnostics(interaction, framePalette)
                    ))
                |> Option.orElseWith (fun () -> companionBackdrop |> Option.map (fun backdrop _ _ _ -> Some backdrop))

            let companionDisplays =
                CellDisplay.Ordered
                |> List.map (fun mode -> mode, companion.NextDisplay mode)
                |> Map.ofList

            let nextCompanionCharacter =
                match state.preferences.avatar, state.interaction.avatar with
                | None,
                  Some {
                           uiHidden = true
                           display = StageDisplay.Companion _
                       } -> companion.NextCharacter state
                | _ -> None

            let terminalLink =
                match terminalCapabilities with
                | Some caps when caps.Multiplexed -> Some "in tmux/screen"
                | Some caps when caps.RemoteSession -> Some "over SSH/Mosh"
                | _ -> None

            framePalette, terminalLink, companionDisplays, nextCompanionCharacter, renderAvatar

        member _.NotifyUserActivity() =
            avatar |> Option.iter (fun (view, _) -> view.NotifyUserActivity())
            companion.NotifyUserActivity()

        member _.FrameDrawn(cells: CellBuffer) =
            avatar
            |> Option.iter (fun (view, _) -> view.PublishScrims(cells.Width, cells.Height, cells.GraphicsScrims))

        member _.FrameCompleted(timing) =
            avatar |> Option.iter (fun (value, _) -> value.FrameCompleted timing)

        member _.BeforeFrame(state) =
            publish state

            avatar
            |> Option.bind (fun (value, _) -> value.BeforeFrame())
            |> Option.iter (fun problem ->
                clearAvatar ()
                act (ClientAction.DisableAvatar problem))

            companion.BeforeFrame() |> Option.iter (ClientAction.AvatarNotice >> act)

        member _.UpdateFeedback(feedback) =
            match companion.TakeDiscoveryWarningChange() with
            | Some(CompanionDiscoveryWarning.Show warning) ->
                let updated = ClientFeedback.attention warning feedback
                companionDiscoveryProgress <- updated.progress
                updated
            | Some CompanionDiscoveryWarning.Clear ->
                let updated =
                    match companionDiscoveryProgress, feedback.progress with
                    | Some previous, Some current when obj.ReferenceEquals(previous, current) ->
                        { feedback with progress = None }
                    | _ -> feedback

                companionDiscoveryProgress <- None
                updated
            | None -> feedback

        member _.StopCompanion() =
            (companion :> IAsyncDisposable).DisposeAsync().AsTask()

        member _.StopAvatar() =
            takeAvatar ()
            |> Option.iter (fun value -> Task.Run(value.Dispose) |> trackRetirement)

        member _.Completion =
            Task.WhenAll(
                seq {
                    yield themeDiscovery.Completion
                    yield companionDiscovery.Completion
                    yield! retirements
                }
            )
