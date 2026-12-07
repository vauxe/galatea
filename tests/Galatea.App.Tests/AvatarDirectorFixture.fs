module internal Galatea.App.AvatarDirectorFixture

open Galatea.Tui
open Galatea.Avatar
open Galatea.Terminal

[<NoComparison>]
type Observation =
    {
        snapshot: ClientSnapshot option
        input: Galatea.Avatar.DirectorInput option
    }

    member this.LastModelActivityAt =
        this.snapshot
        |> Option.bind _.director.lastModelActivityMs
        |> Option.map (fun ms -> float ms / 1000.)

    member this.HasError = this.snapshot |> Option.exists _.director.hasError

    member this.ModelActive =
        this.input
        |> Option.exists (fun input -> input.IsThinking || input.IsRunningTool || input.IsStreaming)

    member this.Connected =
        this.snapshot
        |> Option.exists (fun snapshot ->
            snapshot.connected
            && (match snapshot.director.connection with
                | DirectorConnection.AwaitingRefresh _ -> false
                | _ -> true))

    member this.Stepping =
        this.snapshot
        |> Option.exists (fun snapshot ->
            this.Connected
            && (snapshot.director.session
                |> Option.bind snapshot.sessions.detail
                |> Option.exists _.stepping))

    member this.Compacting =
        this.snapshot
        |> Option.exists (fun snapshot -> snapshot.director.compaction.IsSome)

let advance nowMs before (snapshot: ClientSnapshot) =
    let signals =
        AvatarDirectorBridge.advance nowMs (Option.map DirectorInput.project before) (DirectorInput.project snapshot)

    { snapshot with director = signals }

let initial = { snapshot = None; input = None }

let observe now clickRevision inactivitySeconds sleepSeconds snapshot previous =
    let snapshot =
        { snapshot with
            director =
                previous.snapshot
                |> Option.map _.director
                |> Option.defaultValue DirectorSignals.empty
        }

    let committed = advance (int64 (now * 1000.)) previous.snapshot snapshot

    let input =
        AvatarDirectorBridge.observe
            (int64 (now * 1000.))
            now
            clickRevision
            inactivitySeconds
            sleepSeconds
            (DirectorInput.project committed)

    input,
    {
        snapshot = Some committed
        input = Some input
    }

let step input previous current director =
    let identity observation =
        observation.snapshot
        |> Option.map (fun snapshot -> snapshot.active, snapshot.director.session)

    AvatarDirector.step
        input
        (if identity previous <> identity current then
             AvatarDirector.initial
         else
             director)

open System
open System.Runtime.CompilerServices

let private scenarios = ConditionalWeakTable<obj, ClientSnapshot option ref>()

let private prepareScenario owner snapshot =
    let previous = scenarios.GetValue(owner, fun _ -> ref None)

    let snapshot =
        { snapshot with
            director =
                previous.Value
                |> Option.map _.director
                |> Option.defaultValue DirectorSignals.empty
        }

    let next = advance Environment.TickCount64 previous.Value snapshot

    previous.Value <- Some next
    next

type CompanionScenario
    (
        directory: string option,
        invalidate: unit -> unit,
        ?inactivitySleepSeconds: float,
        ?glyphAtlas: Lazy<GlyphFitter.Template array>,
        ?discoverOnCreate: bool,
        ?renderFrame: CompanionRenderRequest -> TerminalFrame.Image,
        ?getTimestamp: unit -> int64
    ) =
    let view =
        new CompanionView(
            invalidate,
            ?glyphAtlas = glyphAtlas,
            ?renderFrame = renderFrame,
            ?getTimestamp = getTimestamp
        )

    let director =
        AvatarDirectorRunner(
            defaultArg inactivitySleepSeconds AvatarDirector.defaultSleepSeconds,
            ?getTimestamp = getTimestamp
        )

    let mutable packs: CompanionPack list = []
    let mutable last: (ClientSnapshot * TerminalPalette) option = None
    let mutable notice = None

    let setPacks catalog =
        packs <- fst catalog
        view.ObserveCatalog catalog

    let publish width height snapshot palette advanceSignals =
        let snapshot = { snapshot with companionPacks = packs }

        let snapshot =
            if advanceSignals then
                prepareScenario view snapshot
            else
                snapshot

        last <- Some(snapshot, palette)

        let pack =
            if snapshot.preferences.avatar.IsSome then
                None
            else
                DirectorInput.resolveCompanion snapshot |> Option.filter view.IsHealthy

        view.Publish(
            width,
            height,
            snapshot.preferences.companion,
            pack,
            palette,
            false,
            director.Publish(DirectorInput.project snapshot)
        )

    let poke () =
        director.Poke()
        invalidate ()

    do
        if defaultArg discoverOnCreate true then
            directory
            |> Option.iter (fun path -> setPacks (CompanionCatalog.discover Threading.CancellationToken.None path))

    member _.View = view
    member _.Packs = packs
    member _.Output = view.Output
    member _.CacheHits = view.CacheHits
    member _.CacheMisses = view.CacheMisses
    member _.WakeupScheduled = view.WakeupScheduled

    member _.BeforeFrame() =
        let pending = notice
        notice <- None
        view.BeforeFrame() |> Option.orElse pending

    member _.SetPacks(catalog) = setPacks catalog
    member _.TakeDiscoveryWarningChange() = view.TakeDiscoveryWarningChange()

    member _.Resolve(snapshot) =
        DirectorInput.resolveCompanion { snapshot with companionPacks = packs }
        |> Option.filter view.IsHealthy

    member this.NextCharacter(snapshot) =
        view.NextCharacter(snapshot.preferences.companion.Mode, this.Resolve(snapshot) |> Option.map _.Id, packs)

    member _.PublishScenario
        (width, height, _avatar: AvatarInteraction, snapshot: ClientSnapshot, ?palette, ?appearance, ?advanceSignals)
        =
        let snapshot =
            { snapshot with
                preferences =
                    { snapshot.preferences with
                        companion =
                            { defaultArg appearance snapshot.preferences.companion with
                                Mode = snapshot.preferences.companion.Mode
                            }
                    }
            }

        publish width height snapshot (defaultArg palette TerminalTheme.avatarPalette) (defaultArg advanceSignals true)

    member _.RenderBackdrop(width, height, avatar, dispatch, palette) =
        view.RenderBackdrop(width, height, avatar, dispatch, poke, palette)

    member _.RenderDiagnostics(columns, avatar, palette) =
        view.RenderDiagnostics(columns, avatar, palette)

    member _.CanRenderBackdrop(width, height, _avatar: AvatarInteraction) = view.CanRenderBackdrop(width, height)
    member _.NextDisplay(mode) = view.NextDisplay(mode)
    member _.NotifyUserActivity() = director.NotifyUserActivity()
    member _.ConfigureTerminal(caps) = view.ConfigureTerminal caps

    member _.LayoutBackdrop(width, height, avatar, dispatch) =
        view.RenderBackdrop(width, height, avatar, dispatch, poke, TerminalTheme.avatarPalette)

    member _.GalleryRequest(width, height, appearance, pack, silhouette, palette) =
        view.GalleryRequest(width, height, appearance, pack, silhouette, palette)

    member _.RequestGallery(requests) = view.RequestGallery requests
    member _.GalleryFrame(request) = view.GalleryFrame request
    member _.Suspend() = view.Suspend()
    member _.WaitForRenderAsync() = view.WaitForRenderAsync()

    member _.Poke(column, row) =
        let hit = view.Hit(column, row)

        if hit then
            poke ()

        hit

    member _.RenderBackdropReadyAsync(width, height, avatar, dispatch, palette) =
        task {
            match last with
            | Some(snapshot, prior) when prior <> palette -> publish width height snapshot palette false
            | _ -> ()

            do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 10.)
            notice <- view.BeforeFrame() |> Option.orElse notice
            return view.RenderBackdrop(width, height, avatar, dispatch, poke, palette)
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            (view :> IAsyncDisposable).DisposeAsync()

let private pmxDirectors = ConditionalWeakTable<AvatarView, AvatarDirectorRunner>()
let private republish = ConditionalWeakTable<AvatarView, (unit -> unit) ref>()

type PmxScenario =
    static member Create(options, renderer, invalidate, ?measurements, ?inactivitySleepSeconds, ?getTimestamp) =
        let view =
            new AvatarView(options, renderer, invalidate, ?measurements = measurements, ?getTimestamp = getTimestamp)

        let director =
            AvatarDirectorRunner(
                defaultArg inactivitySleepSeconds AvatarDirector.defaultSleepSeconds,
                ?getTimestamp = getTimestamp
            )

        pmxDirectors.Add(view, director)
        view

type AvatarView with
    member this.PublishScenario
        (width, height, avatar, snapshot: ClientSnapshot, ?palette, ?scrimsFollow, ?color, ?advanceSignals)
        =
        let director =
            pmxDirectors.GetValue(this, fun _ -> AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds))

        let publish () =
            let snapshot =
                if defaultArg advanceSignals true then
                    prepareScenario this snapshot
                else
                    snapshot

            let options = defaultArg snapshot.preferences.avatar this.Options

            let display =
                AvatarInteraction.display snapshot.terminalGraphics (Some options) snapshot.preferences.companion

            let mode =
                match display with
                | StageDisplay.Pmx(mode, _) -> mode
                | StageDisplay.Companion mode -> AvatarRenderMode.Cell mode

            this.Publish(
                width,
                height,
                avatar,
                mode,
                defaultArg color options.Color,
                director.Publish(DirectorInput.project snapshot),
                defaultArg palette TerminalTheme.avatarPalette,
                defaultArg scrimsFollow false
            )

        republish.GetValue(this, fun _ -> ref ignore).Value <- publish
        publish ()

    member this.NotifyUserActivity() =
        pmxDirectors
            .GetValue(this, fun _ -> AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds))
            .NotifyUserActivity()

        republish.GetValue(this, fun _ -> ref ignore).Value()
