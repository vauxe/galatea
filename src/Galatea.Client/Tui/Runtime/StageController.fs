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
        let mutable avatar: AvatarView option = None
        let director = AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)

        let poke () =
            director.Poke()
            invalidate ()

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

        let companion = new CompanionView(invalidate, ?glyphAtlas = companionGlyphAtlas)

        let mutable companionDiscoveryProgress: ClientProgress option = None

        let mutable paletteKey = ValueNone

        let mutable backdropPalette =
            lazy
                ({ TerminalTheme.avatarPalette with
                    CursorColor = palette.CursorColor
                    SelectionTint = palette.SelectionTint
                    Surface = palette.Surface
                })

        let mutable lastCatalog = Map.empty

        let activeData (catalog: Map<string, VsCodeTheme.CustomTheme>) =
            function
            | ClientTheme.Custom id -> catalog.TryFind id |> Option.map _.data
            | _ -> None

        let refreshPalette (state: ClientSnapshot) =
            let catalog = state.customThemes

            let theme =
                if state.setup.IsSome then
                    state.preferences.theme
                else
                    ClientState.displayedTheme state

            match terminalCapabilities, paletteKey with
            | Some caps, ValueSome(struct (cachedTheme, cachedCaps, data)) when
                theme = cachedTheme
                && (obj.ReferenceEquals(caps, cachedCaps) || caps = cachedCaps)
                && (obj.ReferenceEquals(catalog, lastCatalog) || activeData catalog theme = data)
                ->
                lastCatalog <- catalog
                false
            | Some caps, _ ->
                let resolved = TerminalTheme.resolveWith catalog theme caps
                let changed = resolved <> palette
                palette <- resolved
                lastCatalog <- catalog
                paletteKey <- ValueSome(struct (theme, caps, activeData catalog theme))

                backdropPalette <-
                    lazy
                        (if palette.RecessedWell <> Color.Default then
                             TerminalTheme.overBackdrop palette
                         elif caps.Output.ColorDepth = Palette16 then
                             TerminalTheme.ansi16WithBackdrop TerminalTheme.avatarPalette
                         else
                             let avatarPalette =
                                 TerminalTheme.resolve ClientTheme.Dark caps |> TerminalTheme.overBackdrop

                             { avatarPalette with
                                 CursorColor = palette.CursorColor
                                 SelectionTint = palette.SelectionTint
                                 Surface = palette.Surface
                             })

                changed
            | _ -> false

        let framePalette (state: ClientSnapshot) =
            let struct (columns, lines) = device.Size

            let backdropActive =
                if state.preferences.avatar.IsSome then
                    state.interaction.avatar.IsSome
                    && TerminalLayout.pmxBackdropActive columns lines
                else
                    companion.CanRenderBackdrop(columns, lines)

            if backdropActive then backdropPalette.Value else palette

        let takeAvatar () =
            let current = avatar
            avatar <- None
            current

        let clearAvatar () =
            takeAvatar ()
            |> Option.iter (fun old ->
                let running =
                    task {
                        try
                            do! old.CloseAsync()
                        // boundary: Report retired renderer cleanup failures to the UI loop.
                        with error ->
                            do!
                                enqueue (fun () ->
                                    act (ClientAction.Notice("Avatar renderer cleanup failed: " + error.Message)))
                    }

                trackRetirement running)

        let publishWorkspace (state: ClientSnapshot) performance =
            let struct (columns, lines) = device.Size

            match avatar, state.interaction.avatar, state.preferences.avatar, state.stageDisplay with
            | Some view, Some interaction, Some options, StageDisplay.Pmx(mode, _) ->
                companion.Suspend()
                view.Publish(columns, lines, interaction, mode, options.Color, performance, framePalette state, true)
            | _, Some _, None, _ ->
                let pack = DirectorInput.resolveCompanion state |> Option.filter companion.IsHealthy

                companion.Publish(
                    columns,
                    lines,
                    state.preferences.companion,
                    pack,
                    backdropPalette.Value,
                    false,
                    performance
                )
            | _ -> companion.Suspend()

            companion.RequestGallery []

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
                (fun (packs, problems) ->
                    companion.ObserveCatalog(packs, problems)
                    post (ClientEvent.CompanionPacksDiscovered packs)),
                cancellation
            )

        let applyAvatar (nextOptions: AvatarOptions option) =
            match nextOptions, avatar with
            | Some options, Some view when view.Options.Model = options.Model -> ()
            | None, _ -> clearAvatar ()
            | Some options, _ ->
                clearAvatar ()

                try
                    let view = createAvatar options invalidate
                    avatar <- Some view
                    terminalCapabilities |> Option.iter view.ConfigureTerminal
                    view.Start()
                // boundary: An optional renderer failure leaves the client running.
                with error ->
                    clearAvatar ()
                    act (ClientAction.AvatarNotice("Avatar disabled: " + error.Message))

        let setupPalette (state: ClientSnapshot) (wizard: SetupWizard.Model) =
            let preview = SetupWizard.preview state.setupData wizard

            let active =
                match wizard.step with
                | SetupWizard.Companion _ -> SetupWizard.hasRelease state.setupData
                | _ ->
                    let struct (columns, rows) = device.Size

                    let layout = SetupWizardView.layout columns rows true

                    match SetupWizardView.viewport columns rows layout, preview with
                    | Some(width, height), Some(options, pack) -> companion.CanPreview(width, height, options, pack)
                    | _ -> false

            if active then
                { backdropPalette.Value with
                    Background = palette.Background
                }
            else
                palette

        member _.Reload() =
            companionsDirectory |> Option.iter (fun _ -> companionDiscovery.Reload())

        member _.ReloadThemes() = themeDiscovery.Reload()

        member _.ApplyAvatar(options) = applyAvatar options

        member _.Pan(state: ClientSnapshot, width, height, dx, dy) =
            match avatar, state.interaction.avatar with
            | Some view, Some interaction ->
                let camera = AvatarInteraction.applyToScene interaction Scene.initial
                act (ClientAction.Avatar(AvatarAction.SetPan(view.Pan(width, height, dx, dy, camera))))
            | _ -> ()

        member _.ConfigureTerminal(capabilities) =
            terminalCapabilities <- Some capabilities
            companion.ConfigureTerminal capabilities
            avatar |> Option.iter (fun view -> view.ConfigureTerminal capabilities)

        member _.PrepareSetup(dispatch, state, wizard) =
            let struct (columns, rows) = device.Size
            let current = setupPalette state wizard

            current, SetupWizardRunner.view columns rows current companion dispatch state wizard

        member _.PrepareFrame(state: ClientSnapshot) =
            refreshPalette state |> ignore
            let struct (columns, lines) = device.Size
            let stagePalette = framePalette state

            let companionBackdrop =
                match state.preferences.avatar, state.interaction.avatar with
                | None, Some interaction ->
                    companion.RenderBackdrop(columns, lines, interaction, act, poke, stagePalette)
                    |> Option.map (fun backdrop ->
                        backdrop, companion.RenderDiagnostics(columns, interaction, stagePalette))
                | _ -> None

            let framePalette =
                if state.preferences.avatar.IsSome || companionBackdrop.IsSome then
                    stagePalette
                else
                    palette

            let renderAvatar =
                avatar
                |> Option.map (fun view width height interaction ->
                    Some(
                        view.RenderBackdrop(width, height, interaction, act, director.NotifyUserActivity, framePalette),
                        view.RenderDiagnostics(width, interaction, framePalette)
                    ))
                |> Option.orElseWith (fun () -> companionBackdrop |> Option.map (fun backdrop _ _ _ -> Some backdrop))

            let companionDisplays =
                CellDisplay.Ordered
                |> List.map (fun mode -> mode, companion.NextDisplay mode)
                |> Map.ofList

            let nextCompanionCharacter =
                match state.preferences.avatar, state.interaction.avatar with
                | None, Some { uiHidden = true } ->
                    let resolved =
                        DirectorInput.resolveCompanion state
                        |> Option.filter companion.IsHealthy
                        |> Option.map _.Id

                    companion.NextCharacter(state.preferences.companion.Mode, resolved, state.companionPacks)
                | _ -> None

            let terminalLink =
                match terminalCapabilities with
                | Some caps when caps.Multiplexed -> Some "in tmux/screen"
                | Some caps when caps.RemoteSession -> Some "over SSH/Mosh"
                | _ -> None

            framePalette, terminalLink, companionDisplays, nextCompanionCharacter, renderAvatar

        member _.NotifyUserActivity() = director.NotifyUserActivity()

        member _.FrameDrawn(cells: CellBuffer) =
            avatar
            |> Option.iter (fun view -> view.PublishScrims(cells.Width, cells.Height, cells.GraphicsScrims))

        member _.FrameCompleted(timing) =
            avatar |> Option.iter (fun view -> view.FrameCompleted timing)

        member _.BeforeFrame(state, directorInput) =
            let paletteChanged = refreshPalette state
            let performance = director.Publish directorInput
            let companionNotice = companion.BeforeFrame()

            match state.setup with
            | None -> publishWorkspace state performance
            | Some wizard ->
                let current = setupPalette state wizard
                let struct (columns, rows) = device.Size
                SetupWizardRunner.prepare columns rows current companion performance state wizard

            avatar
            |> Option.bind (fun view -> view.BeforeFrame())
            |> Option.iter (fun problem ->
                clearAvatar ()
                act (ClientAction.AvatarNotice problem))

            companionNotice
            |> Option.iter (fun notice ->
                if state.setup.IsSome then
                    post (ClientEvent.Setup(SetupWizard.Msg.OperationNotice notice))
                else
                    act (ClientAction.AvatarNotice notice))

            paletteChanged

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
            |> Option.iter (fun value -> value.CloseAsync() |> trackRetirement)

        member _.Completion =
            Task.WhenAll(
                seq {
                    yield themeDiscovery.Completion
                    yield companionDiscovery.Completion
                    yield! retirements
                }
            )
