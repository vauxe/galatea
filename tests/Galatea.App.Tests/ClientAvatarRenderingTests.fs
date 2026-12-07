module Galatea.App.ClientAvatarRenderingTests

open Galatea.App.AvatarDirectorFixture
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

open Galatea.App.ClientAvatarFixture

let private backpressure =
    testCaseTask "blocked output preserves displayed hits and the latest companion while input fills"
    <| fun () ->
        task {
            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
            let token = lifetime.Token

            let signal () =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let writing, committed, clicked, full = signal (), signal (), signal (), signal ()
            let oldStarted, newStarted, tileStarted = signal (), signal (), signal ()
            use releaseOld = new ManualResetEventSlim()
            use releaseNew = new ManualResetEventSlim()
            use releaseUi = new ManualResetEventSlim()

            let terminal =
                TestTerminalDevice(
                    40,
                    14,
                    beforeWrite =
                        (fun text cancellation ->
                            if text.Contains("BLOCK", StringComparison.Ordinal) then
                                writing.TrySetResult() |> ignore
                                cancellation.WaitHandle.WaitOne() |> ignore
                                cancellation.ThrowIfCancellationRequested())
                )

            let inner = terminal :> ITerminalDevice
            let mutable reads = 0

            let device =
                { new ITerminalDevice with
                    member _.Size = inner.Size
                    member _.Start() = inner.Start()
                    member _.Stop() = inner.Stop()
                    member _.Write(text, cancellation) = inner.Write(text, cancellation)

                    member _.Read cancellation =
                        task {
                            let! bytes = inner.Read cancellation

                            if bytes = "x"B && Interlocked.Increment(&reads) = 33 then
                                full.TrySetResult() |> ignore

                            return bytes
                        }

                    [<CLIEvent>]
                    member _.Resized = inner.Resized
                }

            use packs = new Packs()
            use renderer = new CompanionRenderer()
            let mutable tiles = 0
            let mutable invalidate = ignore

            use companion =
                new CompanionScenario(
                    Some packs.Directory,
                    (fun () -> invalidate ()),
                    getTimestamp = (fun () -> 0L),
                    renderFrame =
                        (fun request ->
                            if request.FitCanvas then
                                if request.Silhouette then
                                    tileStarted.TrySetResult() |> ignore
                                else
                                    Interlocked.Increment(&tiles) |> ignore
                            elif request.Pack.Id = "deepseek" then
                                oldStarted.SetResult()
                                releaseOld.Wait token
                            else
                                newStarted.SetResult()
                                releaseNew.Wait token

                            if request.FitCanvas then
                                use tileRenderer = new CompanionRenderer()
                                tileRenderer.Render request
                            else
                                renderer.Render request)
                )

            let mutable moved = false

            let element () =
                Ui.vertical
                    [
                        if moved then
                            Ui.text "BLOCK"
                        Ui.button "Select" (fun () -> clicked.TrySetResult() |> ignore)
                        |> Ui.key "select"
                        yield! companion.LayoutBackdrop(40, 10, interaction, ignore) |> Option.toList
                    ]

            let frameCompleted = fun _ -> committed.TrySetResult() |> ignore

            let app =
                UiApp(
                    device,
                    (fun () -> UiFrame.Plain(element ())),
                    frameInterval = TimeSpan.Zero,
                    frameCompleted = frameCompleted
                )

            invalidate <- app.Invalidate

            let stage id =
                let snapshot = state false |> selectCompanion (CompanionMode.Character id)
                companion.PublishScenario(40, 10, interaction, snapshot)
                companion.RenderBackdrop(40, 10, interaction, ignore, palette) |> ignore

            let running = app.RunAsync token

            use _run =
                { new IAsyncDisposable with
                    member _.DisposeAsync() =
                        app.Stop()
                        releaseUi.Set()
                        releaseNew.Set()
                        releaseOld.Set()
                        ValueTask(running)
                }

            do! committed.Task.WaitAsync token

            app.Post(fun () ->
                moved <- true
                stage "deepseek")

            do! writing.Task.WaitAsync token
            do! oldStarted.Task.WaitAsync token
            let selected = signal ()

            app.Post(fun () ->
                stage "claude"
                let pack = companion.Packs |> List.find (fun p -> p.Id = "claude")

                let tile =
                    companion.GalleryRequest(12, 6, CompanionOptions.defaults, pack, false, palette)

                companion.RequestGallery
                    [
                        tile
                        { tile with
                            Pack = { pack with DisplayName = "Reloaded" }
                        }
                        { tile with Silhouette = true }
                    ]

                selected.SetResult())

            do! selected.Task.WaitAsync token
            releaseOld.Set()
            do! newStarted.Task.WaitAsync token
            Expect.equal (Volatile.Read(&tiles)) 0 "pending stage has priority over the new gallery"

            let checkedFrame = signal ()

            app.Post(fun () ->
                expectPlaceholder 40 10 (companion.RenderBackdrop(40, 10, interaction, ignore, palette))
                Expect.isFalse (companion.Poke(20, 5)) "obsolete result supplies no hit map"
                checkedFrame.SetResult())

            do! checkedFrame.Task.WaitAsync token
            releaseNew.Set()
            do! tileStarted.Task.WaitAsync token
            do! companion.WaitForRenderAsync().WaitAsync token
            Expect.equal (Volatile.Read(&tiles)) 1 "equal tiles in a complete gallery message render once"
            Expect.equal (app.Bounds "select" |> Option.map _.Y) (Some 0) "displayed control stays on row zero"
            terminal.Push "\u001b[<0;2;1M\u001b[<0;2;1m"
            do! clicked.Task.WaitAsync token
            let held = signal ()

            app.Post(fun () ->
                companion.BeforeFrame() |> Option.iter failtest
                Expect.isTrue (companion.Poke(20, 5)) "new selection owns the accepted image"
                held.SetResult()
                releaseUi.Wait token)

            do! held.Task.WaitAsync token

            for _ in 1..96 do
                terminal.Push "x"

            do! full.Task.WaitAsync token
            app.Stop()
            releaseUi.Set()
            do! running.WaitAsync token
            Expect.equal reads 33 "32 admitted input batches plus one read awaiting space"
            Expect.isFalse (terminal.Contains "BLOCK") "cancelled output did not replace the committed layout"
        }

let private companionTests =
    testList
        "companion"
        [
            backpressure
            testCaseTask "gallery workers render the visible tiles first and wait for every frame"
            <| fun () ->
                task {
                    use fixture = new CompanionPackFixture.PackFixture()
                    let pack = fixture.Load()
                    let capacity = min 4 (max 1 Environment.ProcessorCount)
                    let started = ConcurrentQueue<CompanionRenderRequest>()

                    let firstWave =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let retiredStarted =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use release = new ManualResetEventSlim()
                    use releaseRetired = new ManualResetEventSlim()
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
                    let token = timeout.Token
                    let mutable count = 0

                    let render (request: CompanionRenderRequest) =
                        started.Enqueue request

                        if request.Columns = 30 then
                            retiredStarted.SetResult()
                            releaseRetired.Wait token
                        else
                            if Interlocked.Increment(&count) = capacity then
                                firstWave.SetResult()

                            release.Wait token

                        use renderer = new CompanionRenderer()
                        renderer.Render request

                    use view = new CompanionView(ignore, renderFrame = render)

                    let tile width silhouette =
                        view.GalleryRequest(width, 6, CompanionOptions.defaults, pack, silhouette, palette)

                    let requests =
                        [
                            for silhouette in [ true; false ] do
                                for width in 12..19 do
                                    tile width silhouette
                        ]

                    try
                        view.RequestGallery requests
                        let waiting = view.WaitForRenderAsync()
                        do! firstWave.Task.WaitAsync token

                        Expect.equal
                            (Set.ofSeq (Seq.map (fun (r: CompanionRenderRequest) -> r.Columns) started))
                            (Set.ofList [ 12 .. 11 + capacity ])
                            "the bounded first wave takes visible tiles in request order"

                        Expect.all (List.ofSeq started) _.Silhouette "no alternate pose starts ahead of visible tiles"
                        Expect.isFalse waiting.IsCompleted "the workers still own all first-wave renders"
                        release.Set()
                        do! waiting.WaitAsync token
                        Expect.equal started.Count requests.Length "each requested tile renders once"
                        Expect.isNone (view.BeforeFrame()) "every render succeeded"
                        Expect.all requests (view.GalleryFrame >> Option.isSome) "every image is ready"

                        view.RequestGallery [ tile 30 false ]
                        do! retiredStarted.Task.WaitAsync token
                        view.RequestGallery []

                        Expect.all
                            requests
                            (view.GalleryFrame >> Option.isNone)
                            "closing the gallery releases ready tiles"

                        let draining = view.WaitForRenderAsync()
                        Expect.isFalse draining.IsCompleted "retiring a running tile does not make the pool idle"

                        let disposal = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                        Expect.isTrue draining.IsCanceled "shutdown cancels the idle waiter"
                        Expect.isFalse disposal.IsCompleted "shutdown waits for the retired render"
                        releaseRetired.Set()
                        do! disposal.WaitAsync token
                    finally
                        release.Set()
                        releaseRetired.Set()
                }
            testCaseTask "input backdrop layouts preserve stage geometry without rasterizing"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    let snapshot = state false
                    let avatar = interaction
                    view.PublishScenario(80, 24, avatar, snapshot)
                    let layout = view.LayoutBackdrop(80, 24, avatar, ignore) |> Option.get

                    Expect.equal
                        (view.CacheHits, view.CacheMisses)
                        (0L, 0L)
                        "layout before the first frame does not rasterize"

                    let! rendered = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)
                    let rendered = Option.get rendered

                    let before = view.CacheHits, view.CacheMisses

                    for hidden in [ false; true ] do
                        let layout =
                            view.LayoutBackdrop(80, 24, { avatar with uiHidden = hidden }, ignore)
                            |> Option.get

                        Expect.equal layout.Key rendered.Key "stage identity"
                        Expect.equal (UiMeasure.height layout 80) (UiMeasure.height rendered 80) "stage bounds"

                        match layout.Node with
                        | Canvas canvas -> Expect.equal canvas.Focusable hidden "current keyboard focus policy"
                        | _ -> failtest "the backdrop must remain a canvas"

                    Expect.equal layout.Key rendered.Key "first layout uses the same stage"

                    Expect.equal
                        (view.CacheHits, view.CacheMisses)
                        before
                        "repeated input preparation never invokes the renderer"
                }
            testCaseTask "theme changes hide cached companion frames until the new colors are ready"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use renderer = new CompanionRenderer()
                    use release = new ManualResetEventSlim(false)
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let dark =
                        TerminalTheme.resolve
                            ClientTheme.Dark
                            { TerminalCapabilities.Unknown with
                                Output =
                                    { TerminalCapabilities.Unknown.Output with
                                        ColorDepth = TrueColor
                                    }
                            }

                    let light =
                        TerminalTheme.resolve
                            ClientTheme.Light
                            { TerminalCapabilities.Unknown with
                                Output =
                                    { TerminalCapabilities.Unknown.Output with
                                        ColorDepth = TrueColor
                                    }
                            }

                    let struct (lightBackdrop, _) = TerminalTheme.stageColors light

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            ignore,
                            getTimestamp = (fun () -> 0L),
                            renderFrame =
                                (fun request ->
                                    if request.BackdropColor = lightBackdrop then
                                        started.TrySetResult() |> ignore

                                        if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                            failtest "new theme render was not released"

                                    renderer.Render request)
                        )

                    let snapshot = state false
                    view.PublishScenario(80, 24, interaction, snapshot)
                    let! ready = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, dark)
                    Expect.isSome ready "old theme is ready"

                    try
                        view.PublishScenario(80, 24, interaction, snapshot, palette = light)
                        let pending = view.RenderBackdrop(80, 24, interaction, ignore, light) |> Option.get
                        do! started.Task.WaitAsync lifetime.Token

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 80
                                Height = 24
                            }

                        let cells = CellBuffer(80, 24)

                        match pending.Node with
                        | Canvas canvas -> canvas.Draw(Painter(cells, bounds, bounds))
                        | _ -> failtest "backdrop canvas expected"

                        let struct (r, g, b) = lightBackdrop

                        for y in 0..23 do
                            for x in 0..79 do
                                Expect.equal
                                    cells[x, y].Style.Background
                                    (Rgb(r, g, b))
                                    "new canvas replaces old pixels"

                                Expect.equal cells[x, y].Text " " "old character glyphs do not leak"

                        release.Set()
                        do! view.WaitForRenderAsync().WaitAsync lifetime.Token
                        let! updated = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, light)
                        Expect.isSome updated "new theme completes"
                    finally
                        release.Set()
                }
            testCaseTask "auto matches models and explicit packs and off stay deterministic"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)

                    for model, id in
                        [
                            "claude-sonnet-4-6", "claude"
                            "deepseek-reasoner", "deepseek"
                            "unknown", "deepseek"
                        ] do
                        Expect.equal (view.Resolve(companionState model) |> Option.map _.Id) (Some id) "auto selection"

                    let snapshot = companionState "claude"

                    let off =
                        { snapshot with
                            preferences =
                                { snapshot.preferences with
                                    companion =
                                        { CompanionOptions.defaults with
                                            Mode = CompanionMode.Off
                                        }
                                }
                        }

                    Expect.isNone (view.Resolve off) "off"
                    Expect.isNone (view.NextCharacter off) "off has no shortcut"
                    let! stage = renderAsync view interaction off 80 24
                    Expect.isNone stage "off backdrop"
                }
            testCaseTask "next companion follows sorted healthy character IDs"
            <| fun () ->
                task {
                    use packs = new Packs(installed = false)
                    use view = new CompanionScenario(Some packs.Directory, ignore)

                    let next id =
                        view.NextCharacter(state false |> selectCompanion (CompanionMode.Character id))

                    let reload () =
                        view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)

                    Expect.isNone (next "missing") "empty catalog has no shortcut"

                    for id in [ "off"; "auto"; "deepseek" ] do
                        packs.Add id

                    reload ()
                    Expect.equal (view.Packs |> List.map _.Id) [ "deepseek" ] "discovery rejects reserved IDs"
                    Expect.isNone (view.NextCharacter(state false)) "one Auto match does not overwrite Auto"
                    Expect.isNone (next "deepseek") "one selected pack cannot cycle"
                    Expect.equal (next "missing") (Some "deepseek") "missing selection can recover"

                    for id in [ "qwen"; "claude" ] do
                        packs.Add id

                    reload ()

                    Expect.equal
                        (view.NextCharacter(companionState "claude"))
                        (Some "deepseek")
                        "Auto uses its resolved ID"

                    for current, expected in
                        [
                            "claude", "deepseek"
                            "deepseek", "qwen"
                            "qwen", "claude"
                            "missing", "claude"
                        ] do
                        Expect.equal (next current) (Some expected) "cycle and wrap in catalog order"
                }
            testCaseTask "character cycling excludes duplicate IDs that resolve to a faulted first pack"
            <| fun () ->
                task {
                    use packs = new Packs()
                    let original = Path.Combine(packs.Directory, "deepseek")
                    let duplicate = Path.Combine(packs.Directory, "duplicate")
                    Directory.Move(original, duplicate)
                    packs.Add "deepseek"
                    changeRevision packs "deepseek"
                    packs.Add "qwen"

                    let load folder =
                        CompanionPack.load CancellationToken.None (Path.Combine(packs.Directory, folder))
                        |> ok

                    let first, second = load "deepseek", load "duplicate"
                    let claude, qwen = load "claude", load "qwen"
                    use view = new CompanionScenario(None, ignore)
                    view.SetPacks([ claude; first; second; qwen ], [])

                    let choose id =
                        state false |> selectCompanion (CompanionMode.Character id)

                    Expect.equal (view.NextCharacter(choose "deepseek")) (Some "qwen") "duplicate IDs cycle once"
                    File.Delete(Path.Combine(original, "pose.png"))
                    let! broken = renderAsync view interaction (choose "deepseek") 80 24
                    Expect.isNone broken "the explicitly resolved first pack fails to render"
                    Expect.isSome (view.BeforeFrame()) "the first revision is faulted"
                    Expect.isNone (view.Resolve(choose "deepseek")) "explicit resolution still finds the first revision"
                    Expect.equal (view.NextCharacter(choose "claude")) (Some "qwen") "skip the unresolvable ID"
                    Expect.equal (view.NextCharacter(choose "qwen")) (Some "claude") "wrap past the unresolvable ID"

                    view.SetPacks([ claude; second; first; qwen ], [])
                    Expect.equal (view.Resolve(choose "deepseek")) (Some second) "the healthy first match is selectable"
                    Expect.equal (view.NextCharacter(choose "claude")) (Some "deepseek") "the ID becomes a candidate"
                }
            testCaseTask "a render failure from a moved directory cannot disable the rediscovered pack"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use renderer = new CompanionRenderer()
                    use release = new ManualResetEventSlim(false)
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let original = Path.Combine(packs.Directory, "deepseek")
                    let moved = Path.Combine(packs.Directory, "moved")

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            ignore,
                            renderFrame =
                                (fun request ->
                                    if request.Pack.RootDirectory = original then
                                        started.SetResult()

                                        if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                            failtest "old directory render was not released"

                                    renderer.Render request)
                        )

                    let snapshot = state false
                    let initial = view.Resolve snapshot |> Option.get
                    view.PublishScenario(80, 24, interaction, snapshot)
                    expectPlaceholder 80 24 (view.RenderBackdrop(80, 24, interaction, ignore, palette))

                    try
                        do! started.Task.WaitAsync lifetime.Token
                        Directory.Move(original, moved)
                        view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)
                        let rediscovered = view.Resolve snapshot |> Option.get
                        Expect.equal rediscovered.RootDirectory moved "the pack now resolves at its new location"
                        Expect.equal rediscovered.AssetRevision initial.AssetRevision "moving preserves revision"
                        release.Set()
                        do! view.WaitForRenderAsync().WaitAsync lifetime.Token
                        Expect.isNone (view.BeforeFrame()) "the removed directory's failure is discarded"
                        Expect.equal (view.Resolve snapshot) (Some rediscovered) "the new location remains healthy"
                        let! stage = renderAsync view interaction snapshot 80 24
                        Expect.isSome stage "the new location renders"
                        Expect.isTrue (view.Poke(40, 12)) "the new frame supplies artwork and hit data"
                    finally
                        release.Set()
                }
            testCaseTask "2D coalesces streaming lips but presents blink, emotion, and silence immediately"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use renderer = new CompanionRenderer()
                    let requests = ConcurrentQueue<CompanionRenderRequest>()
                    let mutable timestamp = 0L

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            ignore,
                            getTimestamp = (fun () -> Interlocked.Read(&timestamp)),
                            renderFrame =
                                (fun request ->
                                    requests.Enqueue request
                                    renderer.Render request)
                        )

                    let idle = state false

                    let stream chunks pressure =
                        let current = (idle.sessions.detail "main").Value

                        { idle with
                            director =
                                { idle.director with
                                    streamingChunks = chunks
                                }
                            sessions =
                                idle.sessions.observe
                                    DetailSource.Read
                                    ({ current with
                                        context =
                                            { current.context with
                                                estimated_tokens = Some pressure
                                            }
                                    })
                        }
                        |> withItems [ item "stream" ItemKind.Assistant ItemState.Streaming "streaming" None ]

                    let check now avatar snapshot expectedLip expectedFace =
                        task {
                            Interlocked.Exchange(&timestamp, int64 (now * float Stopwatch.Frequency))
                            |> ignore

                            let before = requests.Count

                            view.PublishScenario(
                                80,
                                24,
                                interaction,
                                snapshot,
                                palette = palette,
                                appearance = avatar,
                                advanceSignals = false
                            )

                            Expect.equal view.Output.Value.Lip expectedLip "the director keeps its original lip cadence"
                            let! _ = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, palette)

                            let faces =
                                requests.ToArray() |> Array.skip before |> Array.map _.FaceKey |> Array.toList

                            Expect.equal faces (Option.toList expectedFace) $"2D face requests at %f{now}s"
                        }

                    let at now snapshot lip expected =
                        check now CompanionOptions.defaults snapshot lip expected

                    do! at 0. idle LipStep.Closed (Some "calm_open")
                    do! at 1. (stream 1 0L) LipStep.Small (Some "cheerful_lip_small")
                    do! at 1.04 (stream 2 0L) LipStep.Wide None
                    do! at 1.10 (stream 3 0L) LipStep.HappyOpen None
                    do! at 1.181 (stream 3 0L) LipStep.HappyOpen (Some "cheerful_lip_happy_open")
                    do! at 1.21 (stream 4 0L) LipStep.Closed None
                    do! at 1.23 idle LipStep.Closed (Some "cheerful_open")
                    do! at 1.25 (stream 1 0L) LipStep.Small (Some "cheerful_lip_small")

                    do! at 3.70 (stream 2 0L) LipStep.Wide (Some "cheerful_lip_wide")
                    do! at 3.75 (stream 3 0L) LipStep.HappyOpen None
                    do! at 3.801 (stream 4 0L) LipStep.Closed (Some "cheerful_half")
                    Expect.equal view.Output.Value.Blink BlinkPhase.HalfClosed "blink changes the face immediately"
                    do! at 4.02 (stream 4 900L) LipStep.Closed (Some "cheerful_open")
                    do! at 4.58 (stream 5 900L) LipStep.Small (Some "cheerful_lip_small")
                    do! at 4.64 (stream 6 900L) LipStep.Wide (Some "calm_lip_wide")
                    Expect.isTrue view.Output.Value.Speaking "emotion changes during the same stream"

                    let mono =
                        { CompanionOptions.defaults with
                            Color = StageColor.Mono
                        }

                    do! at 4.68 (stream 7 900L) LipStep.HappyOpen None
                    do! check 4.70 mono (stream 7 900L) LipStep.HappyOpen (Some "calm_lip_happy_open")
                    do! check 5.01 mono (stream 8 900L) LipStep.Closed (Some "calm_open")
                    do! check 5.02 mono (stream 9 900L) LipStep.Small None
                    do! check 5.35 CompanionOptions.defaults (stream 9 900L) LipStep.Small (Some "calm_lip_small")
                    do! check 5.371 CompanionOptions.defaults (stream 9 900L) LipStep.Closed (Some "calm_open")
                    Expect.isTrue view.Output.Value.Speaking "a quiet stream closes before it completes"

                    do! at 5.39 (stream 9 900L |> withItems []) LipStep.Closed None
                    do! at 5.40 (stream 4 900L) LipStep.Closed None
                    do! at 5.42 (stream 5 900L) LipStep.Small (Some "calm_lip_small")
                }
            for switchSession in [ true; false ] do
                testCaseTask (
                    if switchSession then
                        "switching streaming Sessions resets companion lip pacing"
                    else
                        "a chunk immediately reopens the companion mouth after a streaming pause"
                )
                <| fun () ->
                    task {
                        use packs = new Packs()
                        use renderer = new CompanionRenderer()
                        let faces = ConcurrentQueue<string>()
                        let mutable timestamp = 0L

                        use view =
                            new CompanionScenario(
                                Some packs.Directory,
                                ignore,
                                getTimestamp = (fun () -> Interlocked.Read(&timestamp)),
                                renderFrame =
                                    (fun request ->
                                        faces.Enqueue request.FaceKey
                                        renderer.Render request)
                            )

                        let stream chunks (snapshot: ClientSnapshot) =
                            { snapshot with
                                director =
                                    { snapshot.director with
                                        streamingChunks = chunks
                                    }
                            }
                            |> ClientConversations.change
                                snapshot.active.target
                                (ConversationState.updateTimeline (
                                    ConversationTimeline.put (
                                        item "stream" ItemKind.Assistant ItemState.Streaming "text" None
                                    )
                                ))

                        let renderAt milliseconds snapshot face =
                            task {
                                Interlocked.Exchange(&timestamp, milliseconds * Stopwatch.Frequency / 1000L)
                                |> ignore

                                view.PublishScenario(
                                    80,
                                    24,
                                    interaction,
                                    snapshot,
                                    palette = palette,
                                    advanceSignals = false
                                )

                                let! _ = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, palette)
                                Expect.isTrue view.Output.Value.Speaking "the director still observes streaming"
                                Expect.equal view.Output.Value.FaceKey face "the director selects the expected face"
                                Expect.sequenceEqual (faces.ToArray()) [ face ] "the face renders on this frame"
                                faces.Clear()
                            }

                        let first = stream 1 (state false)
                        do! renderAt 1000L first "cheerful_lip_small"

                        if switchSession then
                            do! renderAt 1020L (switchTo "other" false first |> stream 2) "cheerful_lip_wide"
                        else
                            do! renderAt 1351L first "cheerful_open"
                            do! renderAt 1360L (stream 2 first) "cheerful_lip_wide"
                    }
            for corrupt in [ false; true ] do
                testCaseTask (
                    if corrupt then
                        "corrupt uncached pose disables only its revision"
                    else
                        "deleted uncached pose degrades to native canvas with one notice"
                )
                <| fun () ->
                    task {
                        use packs = new Packs()
                        use view = new CompanionScenario(Some packs.Directory, ignore)
                        let snapshot = state false
                        let! natural = renderAsync view interaction snapshot 84 24
                        Expect.isSome natural "valid natural pose cached"
                        Expect.isTrue (view.Poke(42, 12)) "trigger proud pose"
                        let path = Path.Combine(packs.Directory, "deepseek", "proud.png")
                        Directory.CreateDirectory(Path.Combine(packs.Directory, "broken")) |> ignore
                        view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)

                        if corrupt then
                            File.WriteAllBytes(path, [| 1uy |])
                        else
                            File.Delete path

                        view.PublishScenario(84, 24, interaction, snapshot)
                        Expect.equal view.Output.Value.Pose PoseSlot.Proud "uncached pose selected"

                        let! faulted = view.RenderBackdropReadyAsync(84, 24, interaction, ignore, palette)
                        Expect.isNone faulted "expected image failure returns native backdrop"

                        Expect.isFalse (view.Poke(42, 12)) "cached image cleared"
                        Expect.isFalse view.WakeupScheduled "fault cancels timers"
                        let notice = view.BeforeFrame() |> Option.get
                        Expect.stringContains notice "Companion disabled (deepseek):" "notice identifies pack"
                        Expect.isNone (view.BeforeFrame()) "notice is one-time"

                        match view.TakeDiscoveryWarningChange() with
                        | Some(CompanionDiscoveryWarning.Show warning) ->
                            Expect.stringContains warning "broken: " "discovery reports its own warning"
                        | other -> failtestf "Expected a discovery warning, got %O" other

                        let misses = view.CacheMisses
                        let! disabled = renderAsync view interaction snapshot 84 24
                        Expect.isNone disabled "faulted pack stays disabled"
                        Expect.equal view.CacheMisses misses "never retries faulted revision"
                        packs.Add "deepseek"
                        view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)
                        Expect.isNone (view.Resolve snapshot) "same revision stays disabled after reload"

                        Expect.equal (view.NextCharacter snapshot) (Some "claude") "faulted Auto can recover"
                        Expect.isNone (view.NextCharacter(companionState "claude")) "cycling skips the faulted pack"

                        changeRevision packs "deepseek"
                        view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)

                        Expect.equal
                            (view.NextCharacter(companionState "claude"))
                            (Some "deepseek")
                            "new revision can cycle"

                        let! recovered = renderAsync view interaction snapshot 84 24
                        Expect.isSome recovered "new revision renders"
                        Expect.isTrue (view.Poke(42, 12)) "new revision is pickable"
                        Expect.isNone (view.BeforeFrame()) "recovered revision has no notice"
                    }
            for remove in [ false; true ] do
                testCaseTask (
                    if remove then
                        "removing the displayed pack clears its frame before another pack is ready"
                    else
                        "revising the displayed pack clears its frame before its new revision is ready"
                )
                <| fun () ->
                    task {
                        use packs = new Packs()
                        use renderer = new CompanionRenderer()
                        use release = new ManualResetEventSlim(false)

                        let replacement =
                            TaskCompletionSource<CompanionRenderRequest>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let mutable requests = 0

                        use view =
                            new CompanionScenario(
                                Some packs.Directory,
                                ignore,
                                renderFrame =
                                    (fun request ->
                                        requests <- requests + 1

                                        if requests = 2 then
                                            replacement.SetResult request

                                            if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                                failtest "replacement was not released"

                                        renderer.Render request)
                            )

                        let snapshot = state false

                        try
                            let! initial = renderAsync view interaction snapshot 80 24
                            Expect.isSome initial "original stage"
                            let original = view.Resolve(snapshot).Value

                            if remove then
                                Directory.Delete(Path.Combine(packs.Directory, original.Id), true)
                            else
                                changeRevision packs original.Id

                            view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)
                            Expect.isFalse (view.Poke(40, 12)) "the removed revision loses its hit map immediately"

                            view.PublishScenario(80, 24, interaction, snapshot)
                            expectPlaceholder 80 24 (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                            let! request = replacement.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                            Expect.notEqual
                                request.Pack.AssetRevision
                                original.AssetRevision
                                "render uses the new revision"

                            Expect.equal request.Pack.Id (if remove then "claude" else original.Id) "selected pack"
                            release.Set()
                            do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                            Expect.isNone (view.BeforeFrame()) "accept the replacement"
                            Expect.isTrue (view.Poke(40, 12)) "replacement frame is pickable"
                        finally
                            release.Set()
                    }
            testCaseTask "rescanning retains the frame and pending request and switching retains only the visible art"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use renderer = new CompanionRenderer()
                    use releaseOld = new ManualResetEventSlim(false)
                    use releaseNew = new ManualResetEventSlim(false)

                    let oldStarted =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let newStarted =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let actions = ResizeArray<ClientAction>()

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            ignore,
                            renderFrame =
                                (fun request ->
                                    if request.Pack.Id = "claude" then
                                        newStarted.TrySetResult() |> ignore

                                        if not (releaseNew.Wait(TimeSpan.FromSeconds 5.)) then
                                            failtest "new character render was not released"
                                    elif request.Color = StageColor.Mono then
                                        oldStarted.TrySetResult() |> ignore

                                        if not (releaseOld.Wait(TimeSpan.FromSeconds 5.)) then
                                            failtest "old character render was not released"

                                    renderer.Render request)
                        )

                    let snapshot = state false

                    let mono =
                        { CompanionOptions.defaults with
                            Color = StageColor.Mono
                        }

                    let backdrop avatar =
                        view.RenderBackdrop(80, 24, avatar, actions.Add, palette) |> Option.get

                    let center element =
                        let cells = draw 80 24 element
                        cells[40, 12].Style.Background

                    try
                        let! initial = renderAsync view interaction snapshot 80 24
                        let original = center initial.Value
                        view.PublishScenario(80, 24, interaction, snapshot, appearance = mono)
                        let prior = backdrop interaction
                        do! oldStarted.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                        let pending = view.WaitForRenderAsync()

                        view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)
                        view.PublishScenario(80, 24, interaction, snapshot, appearance = mono)
                        Expect.equal (center (backdrop interaction)) original "rescan keeps the original pixels"

                        Expect.isTrue
                            (obj.ReferenceEquals(view.WaitForRenderAsync(), pending))
                            "rescan preserves pending work"

                        Expect.isFalse pending.IsCompleted "the in-flight request remains pending"
                        Expect.isTrue (view.Poke(40, 12)) "rescan keeps current character picking"

                        let next = selectCompanion (CompanionMode.Character "claude") snapshot
                        view.PublishScenario(80, 24, interaction, next, appearance = mono)
                        let retained = backdrop interaction
                        Expect.equal (center retained) original "old pixels stay visible across selection"
                        Expect.isFalse (view.Poke(40, 12)) "retained pixels cannot poke the new character"

                        let bounds =
                            { Rect.Empty with
                                Width = 80
                                Height = 24
                            }

                        let dispatch = ClientAction.FocusRegion FocusRegion.Composer
                        click 40 12 bounds (elementBindings retained)
                        Expect.sequenceEqual actions [ dispatch ] "old character is treated as backdrop"
                        actions.Clear()
                        click 40 12 bounds (elementBindings prior)

                        Expect.sequenceEqual
                            actions
                            [ dispatch ]
                            "a click held over the switch cannot poke the old character"

                        releaseOld.Set()
                        do! newStarted.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                        Expect.isNone (view.BeforeFrame()) "obsolete completion has no feedback"
                        Expect.equal (center (backdrop interaction)) original "obsolete Mono frame is discarded"

                        releaseNew.Set()
                        do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                        Expect.isNone (view.BeforeFrame()) "replacement frame completes"
                        let rendered = backdrop interaction
                        Expect.notEqual (center rendered) original "current request replaces the retained frame"
                        Expect.isTrue (view.Poke(40, 12)) "new character is pickable"
                    finally
                        releaseOld.Set()
                        releaseNew.Set()
                }
            testCaseTask "switching conversations clears companion proud pose"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    let snapshot = { state true with nowMs = 1000L }
                    let! _ = renderAsync view interaction snapshot 84 24

                    let done_ =
                        { settle snapshot with nowMs = 5000L }
                        |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

                    view.PublishScenario(84, 24, interaction, done_)
                    Expect.equal view.Output.Value.Pose PoseSlot.Proud "A celebrates"
                    view.PublishScenario(84, 24, interaction, switchTo "other" false done_)

                    Expect.equal
                        (view.Output.Value.Pose, view.Output.Value.Emotion)
                        (PoseSlot.Natural, DirectorEmotion.Calm)
                        "idle B is clean"
                }
            testCaseTask "no implicit discovery and pack reload is explicit"
            <| fun () ->
                task {
                    use packs = new Packs(installed = false)
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    use isolated = new CompanionScenario(None, ignore)
                    let! stage = renderAsync view interaction (state false) 80 24
                    Expect.isNone stage "empty native canvas"
                    packs.Add "deepseek"
                    Expect.isNone (view.Resolve(state false)) "no implicit polling"
                    view.SetPacks(CompanionCatalog.discover CancellationToken.None packs.Directory)
                    Expect.equal (view.Resolve(state false) |> Option.map _.Id) (Some "deepseek") "reload"
                    Expect.isNone (isolated.Resolve(state false)) "no home probing"
                }
            testCaseTask "pack discovery reports changed sorted problems once and can report them after recovery"
            <| fun () ->
                task {
                    use packs = new Packs(installed = false)
                    use view = new CompanionScenario(None, ignore)
                    let first = Path.Combine(packs.Directory, "broken-a")
                    let second = Path.Combine(packs.Directory, "broken-b")

                    let discover () =
                        CompanionCatalog.discover CancellationToken.None packs.Directory

                    Directory.CreateDirectory first |> ignore
                    let catalog = discover ()
                    let detail = snd catalog |> List.exactlyOne
                    view.SetPacks catalog
                    view.SetPacks catalog
                    Expect.isNone (view.BeforeFrame()) "discovery produces no render failure"

                    Expect.equal
                        (view.TakeDiscoveryWarningChange())
                        (Some(CompanionDiscoveryWarning.Show detail))
                        "one problem shows its detail"

                    Expect.isNone (view.TakeDiscoveryWarningChange()) "warning is consumed"
                    view.SetPacks catalog
                    Expect.isNone (view.TakeDiscoveryWarningChange()) "the same catalog stays quiet"

                    Directory.CreateDirectory second |> ignore
                    let discovered, problems = discover ()

                    let summary =
                        Some(CompanionDiscoveryWarning.Show $"Companion packs skipped (2): %s{detail}")

                    view.SetPacks(discovered, List.rev problems)

                    Expect.equal
                        (view.TakeDiscoveryWarningChange())
                        summary
                        "changed problems show their count and first sorted detail"

                    view.SetPacks(discovered, problems)
                    Expect.isNone (view.TakeDiscoveryWarningChange()) "reordered problems stay quiet"

                    Directory.Delete first
                    Directory.Delete second
                    view.SetPacks(discover ())

                    Expect.equal
                        (view.TakeDiscoveryWarningChange())
                        (Some CompanionDiscoveryWarning.Clear)
                        "recovery clears the warning"

                    Expect.isNone (view.TakeDiscoveryWarningChange()) "recovery is reported once"

                    Directory.CreateDirectory first |> ignore
                    Directory.CreateDirectory second |> ignore
                    view.SetPacks(discover ())

                    Expect.equal
                        (view.TakeDiscoveryWarningChange())
                        summary
                        "the same problems can be reported again after recovery"

                    Expect.isNone (view.TakeDiscoveryWarningChange()) "recurring warning is consumed"

                    view.SetPacks([], [])
                    view.SetPacks(discovered, problems)

                    Expect.equal
                        (view.TakeDiscoveryWarningChange())
                        summary
                        "recovery between frames also resets deduplication"
                }
            for mode in CellDisplay.Ordered do
                testCaseTask $"renders {mode} with frosted scrims and caches"
                <| fun () ->
                    task {
                        use packs = new Packs()
                        use view = new CompanionScenario(Some packs.Directory, ignore)

                        let appearance =
                            { CompanionOptions.defaults with
                                Display = mode
                            }

                        let snapshot = state false |> QueryResponseFixtures.withCompanion appearance
                        let! element = renderAsync view interaction snapshot 80 24
                        let element = Option.get element
                        let cells = draw 80 24 element
                        Expect.equal (cells.Width, cells.Height) (80, 24) "viewport"

                        let shaded =
                            Ui.layers
                                [
                                    Ui.layer element
                                    Ui.layer (Ui.empty |> Ui.fill |> Ui.frostedScrim (Rgb(0uy, 0uy, 0uy)) 0.75)
                                ]
                            |> draw 80 24

                        Expect.isTrue (ValueOption.isNone cells.Graphics) "cell output"
                        Expect.isTrue (ValueOption.isNone shaded.Graphics) "frosted cell output"

                        Expect.notEqual
                            shaded[40, 12].Style.Foreground
                            cells[40, 12].Style.Foreground
                            "scrim dims the character"

                        Expect.equal shaded[40, 12].Text cells[40, 12].Text "scrim preserves the glyph"
                        Expect.isFalse (view.Poke(0, 0)) "transparent cells remain unpickable"
                        Expect.isTrue (view.Poke(40, 12)) "visible art remains pickable"

                        view.PublishScenario(80, 24, interaction, snapshot)
                        let! _ = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, palette)
                        view.PublishScenario(80, 24, interaction, snapshot)
                        let! _ = view.RenderBackdropReadyAsync(80, 24, interaction, ignore, palette)
                        Expect.isGreaterThan view.CacheHits 0L "same frame cached"
                    }
            for corrupt in [ false; true ] do
                testCaseTask $"glyph packaging failure is isolated to Chars (corrupt = %b{corrupt})"
                <| fun () ->
                    task {
                        use packs = new Packs()
                        let path = Path.Combine(packs.Root, "glyphs.bin")
                        Directory.CreateDirectory(Path.Combine(packs.Directory, "broken")) |> ignore

                        if corrupt then
                            File.WriteAllBytes(path, [| 0uy |])

                        let atlas = CompanionEncoder.atlas (fun () -> GlyphCatalog.read path)
                        use view = new CompanionScenario(Some packs.Directory, ignore, glyphAtlas = atlas)
                        let snapshot = state false
                        let! chars = renderAsync view interaction snapshot 80 24
                        Expect.isNone chars "Chars yields native backdrop"
                        let notice = view.BeforeFrame() |> Option.get
                        Expect.stringContains notice "Companion chars unavailable (glyphs.bin)" "packaging notice"

                        match view.TakeDiscoveryWarningChange() with
                        | Some(CompanionDiscoveryWarning.Show warning) ->
                            Expect.stringContains warning "broken: " "the discovery warning stays separate"
                        | other -> failtestf "Expected a discovery warning, got %O" other

                        Expect.isFalse (view.Poke(40, 12)) "no stale hit frame"
                        Expect.isFalse view.WakeupScheduled "unavailable Chars stops animation"
                        let! chars = renderAsync view interaction snapshot 80 24
                        Expect.isNone chars "Chars remains unavailable"
                        Expect.isNone (view.BeforeFrame()) "only one notice"

                        for mode in [ CellDisplay.Pixel; CellDisplay.Braille ] do
                            let appearance =
                                { CompanionOptions.defaults with
                                    Display = mode
                                }

                            let! stage =
                                renderAsync
                                    view
                                    interaction
                                    (snapshot |> QueryResponseFixtures.withCompanion appearance)
                                    80
                                    24

                            Expect.isSome stage "same pack still renders"
                            Expect.isTrue (view.Poke(40, 12)) "same pack still responds to pokes"
                            Expect.isNone (view.BeforeFrame()) "other modes never consult the atlas"

                        let! chars = renderAsync view interaction snapshot 80 24
                        Expect.isNone chars "cycling back yields the native backdrop"
                        Expect.isFalse (view.Poke(40, 12)) "last successful frame is cleared"
                    }
            testCaseTask "Mono uses the palette foreground, falls back by backdrop polarity and invalidates the cache"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)

                    let avatar = AvatarInteraction.initial

                    let snapshot = state false
                    let preferences = snapshot.preferences

                    let mono =
                        { preferences.companion with
                            Color = StageColor.Mono
                            Display = CellDisplay.Braille
                        }

                    view.PublishScenario(
                        80,
                        24,
                        avatar,
                        { snapshot with
                            preferences = { preferences with companion = mono }
                        }
                    )

                    let drawWith palette =
                        task {
                            let! stage = view.RenderBackdropReadyAsync(80, 24, avatar, ignore, palette)
                            return stage |> Option.get |> draw 80 24
                        }

                    for backdrop, ink in
                        [
                            Rgb(10uy, 15uy, 21uy), Rgb(0xE8uy, 0xF6uy, 0xF5uy)
                            Rgb(246uy, 240uy, 230uy), Rgb(0x10uy, 0x18uy, 0x1Buy)
                        ] do
                        let theme =
                            { palette with
                                RecessedWell = backdrop
                                Foreground = Default
                            }

                        let! fallback = drawWith theme
                        let! explicit = drawWith { theme with Foreground = ink }
                        Expect.equal fallback[40, 12] explicit[40, 12] "fallback matches palette-polarity ink"

                        let! changed =
                            drawWith
                                { theme with
                                    Foreground = Rgb(99uy, 155uy, 82uy)
                                }

                        Expect.equal changed[40, 12].Text explicit[40, 12].Text "ink change preserves halftone"

                        Expect.notEqual
                            changed[40, 12].Style.Foreground
                            explicit[40, 12].Style.Foreground
                            "new theme ink misses the frame cache"
                }

            testCaseTask "reported cell pixels preserve the companion aspect ratio"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)

                    let widthAt cellWidth =
                        task {
                            view.ConfigureTerminal
                                { TerminalCapabilities.Unknown with
                                    CellPixels = Some(cellWidth, 16)
                                    KittyGraphics = true
                                    Sixel = true
                                }

                            let! stage = renderAsync view interaction (state false) 100 30
                            let cells = stage |> Option.get |> draw 100 30

                            return
                                [ 0..99 ]
                                |> List.filter (fun x ->
                                    let cell = cells[x, 15]
                                    cell.Text <> " " || cell.Style.Background <> palette.RecessedWell)
                                |> List.length
                        }

                    let! narrow = widthAt 8
                    let! wide = widthAt 16
                    Expect.isGreaterThan wide 0 "the character is visible with wider cells"
                    Expect.isGreaterThan narrow wide "narrower cells need more columns"

                    Expect.isLessThanOrEqual
                        (abs (narrow - wide * 2))
                        2
                        "twice the pixel width needs half as many cells"
                }
            testCaseTask "opaque poke celebrates and transparent background does nothing"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    let snapshot = state false
                    let! _ = renderAsync view interaction snapshot 80 24
                    Expect.isFalse (view.Poke(0, 0)) "transparent"
                    Expect.isTrue (view.Poke(40, 12)) "opaque"
                    view.PublishScenario(80, 24, interaction, snapshot)
                    Expect.equal view.Output.Value.Pose PoseSlot.Proud "poke"
                    Expect.equal view.Output.Value.Emotion DirectorEmotion.Cheerful "cheerful"
                }
            testCaseTask "sleeping companion wakes on opaque poke"
            <| fun () ->
                task {
                    use packs = new Packs()

                    use view =
                        new CompanionScenario(Some packs.Directory, ignore, inactivitySleepSeconds = 0.)

                    let snapshot = state false
                    let! _ = renderAsync view interaction snapshot 80 24
                    Expect.equal view.Output.Value.Pose PoseSlot.Doze "doze"
                    Expect.isFalse (view.Poke(0, 0)) "transparent"
                    Expect.isTrue (view.Poke(40, 12)) "opaque"
                    view.PublishScenario(80, 24, interaction, snapshot)
                    Expect.equal view.Output.Value.Pose PoseSlot.Proud "awake"
                }
            testCaseTask "oversized viewports yield and the same companion resumes after resize"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    let snapshot = state false
                    let resize = renderAsync view interaction snapshot
                    let! active = resize 80 24
                    Expect.isSome active "companion is active"

                    for width, height in [ 1025, 24; 80, 1025; 513, 512 ] do
                        let! stage = resize width height
                        Expect.isNone stage "oversized viewport yields"
                        Expect.isFalse view.WakeupScheduled "no animation timer"
                        Expect.isNone (view.BeforeFrame()) "healthy pack has no fault notice"
                        let! restored = resize 80 24
                        Expect.isSome restored "same pack renders again without a reload"
                }

            testCaseTask "narrow viewports yield and PMX has precedence"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)

                    let! stage = renderAsync view interaction (state false) 20 8
                    Expect.isSome stage "minimum active viewport"

                    Expect.isTrue
                        (view.CanRenderBackdrop(47, 8, interaction))
                        "stage remains available at a supported size"

                    let! stale = view.RenderBackdropReadyAsync(47, 8, interaction, ignore, palette)
                    Expect.isNone stale "an earlier layout cannot supply the new backdrop"

                    for width, height in [ 19, 8; 20, 7; 10, 4 ] do
                        let! stage = renderAsync view interaction (state false) width height
                        Expect.isNone stage "native canvas"
                        Expect.isFalse view.WakeupScheduled "no animation timer"

                    let snapshot = state false

                    let pmx =
                        {
                            Model = "/tmp/fixture.pmx"
                            Display = (AvatarDisplay.Cell CellDisplay.Chars)
                            Color = StageColor.Color
                        }

                    let! companion =
                        renderAsync
                            view
                            interaction
                            { snapshot with
                                preferences =
                                    { snapshot.preferences with
                                        avatar = Some pmx
                                    }
                            }
                            80
                            24

                    Expect.isNone companion "PMX wins"
                }
            testCaseTask "2D starts awake and keeps its pose and wakeup schedule across focus reports"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    let snapshot = state false

                    view.PublishScenario(80, 24, interaction, snapshot)
                    let awake = view.Output.Value
                    Expect.equal awake.Pose PoseSlot.Natural "awake startup"

                    for focused in [ false; true ] do
                        view.PublishScenario(
                            80,
                            24,
                            interaction,
                            { snapshot with
                                windowFocused = focused
                            }
                        )

                        Expect.equal view.Output.Value awake "focus leaves the current pose and transition time alone"
                        Expect.isTrue view.WakeupScheduled "idle wakeup stays scheduled"
                }
        ]

let private cadenceTests =
    testList
        "cadence"
        [
            testCaseTask "companion discovery leaves the loop free and applies only the latest reload"
            <| fun () ->
                task {
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    use release = new ManualResetEventSlim(false)
                    use posted = new SemaphoreSlim(0)

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let actions = ConcurrentQueue<unit -> unit>()
                    let applied = ResizeArray<string list>()
                    let mutable calls = 0

                    let discovery =
                        StageController.CatalogDiscovery(
                            (fun () ->
                                let call = Interlocked.Increment(&calls)

                                if call = 1 then
                                    started.SetResult()

                                    if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                        failtest "discovery was not released"

                                ([]: string list), [ string call ]),
                            (fun action ->
                                task {
                                    actions.Enqueue action
                                    posted.Release() |> ignore
                                }),
                            (snd >> applied.Add),
                            lifetime.Token
                        )

                    try
                        discovery.Reload()
                        do! started.Task.WaitAsync lifetime.Token
                        discovery.Reload()
                        discovery.Reload()
                        Expect.isEmpty applied "reload returns while discovery is blocked"
                        release.Set()
                        do! posted.WaitAsync lifetime.Token
                        do! posted.WaitAsync lifetime.Token

                        for action in actions do
                            action ()

                        Expect.equal calls 2 "pending reloads coalesce"
                        Expect.equal (List.ofSeq applied) [ [ "2" ] ] "stale posted catalog cannot overwrite the latest"
                    finally
                        release.Set()
                        lifetime.Cancel()

                    do! discovery.Completion
                }
            testCaseTask "cold companion frames arrive off-loop and pending viewport requests coalesce"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use release = new ManualResetEventSlim(false)
                    use releaseLatest = new ManualResetEventSlim(false)
                    use renderer = new CompanionRenderer()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let latestStarted =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let requests = ConcurrentQueue<CompanionRenderRequest>()
                    let mutable invalidations = 0

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            (fun () -> Interlocked.Increment(&invalidations) |> ignore),
                            getTimestamp = (fun () -> 0L),
                            renderFrame =
                                (fun request ->
                                    requests.Enqueue request

                                    if requests.Count = 1 then
                                        started.SetResult()

                                        if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                            failtest "render was not released"

                                        raise (CompanionAtlasUnavailable "obsolete viewport")

                                    latestStarted.SetResult()

                                    if not (releaseLatest.Wait(TimeSpan.FromSeconds 5.)) then
                                        failtest "latest render was not released"

                                    renderer.Render request)
                        )

                    let snapshot = state false

                    let request width =
                        view.PublishScenario(width, 24, interaction, snapshot)
                        view.RenderBackdrop(width, 24, interaction, ignore, palette)

                    try
                        Expect.isNone
                            (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                            "viewport is unpublished"

                        expectPlaceholder 80 24 (request 80)
                        do! started.Task.WaitAsync lifetime.Token
                        let originalWaiter = view.WaitForRenderAsync()
                        expectPlaceholder 81 24 (request 81)
                        expectPlaceholder 80 24 (request 80)
                        Expect.isFalse originalWaiter.IsCompleted "replacing blocked work keeps its waiter pending"
                        release.Set()
                        do! latestStarted.Task.WaitAsync lifetime.Token

                        let first, latest =
                            match List.ofSeq requests with
                            | [ first; latest ] -> first, latest
                            | other -> failtestf "Expected only the first and newest renders, got %O" other

                        Expect.equal latest first "the newest request is structurally equal to the obsolete request"
                        Expect.isFalse (obj.ReferenceEquals(first, latest)) "the requests are distinct instances"
                        let idle = view.WaitForRenderAsync()

                        Expect.isFalse
                            originalWaiter.IsCompleted
                            "the original waiter still waits for the latest render"

                        Expect.isFalse idle.IsCompleted "an obsolete failure cannot complete the latest request"
                        Expect.isNone (view.BeforeFrame()) "obsolete failure never reaches frame feedback"
                        releaseLatest.Set()
                        do! originalWaiter.WaitAsync lifetime.Token
                        do! idle.WaitAsync lifetime.Token
                        view.BeforeFrame() |> ignore

                        Expect.isSome
                            (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                            "ready frame is delivered"

                        Expect.isTrue (view.Poke(40, 12)) "the latest frame supplies the hit map"
                        Expect.isNone (view.BeforeFrame()) "obsolete viewport failure is discarded"
                        Expect.isGreaterThan (Volatile.Read(&invalidations)) 0 "worker invalidates the UI"
                    finally
                        release.Set()
                        releaseLatest.Set()

                    do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
                    let afterDispose = Volatile.Read(&invalidations)

                    Expect.isNone
                        (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                        "disposed view cannot enqueue work"

                    Expect.equal (Volatile.Read(&invalidations)) afterDispose "no callbacks after disposal"
                }
            testCaseTask "disposing a companion cancels its render waiter while the worker drains"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use renderer = new CompanionRenderer()
                    use release = new ManualResetEventSlim()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            ignore,
                            renderFrame =
                                (fun request ->
                                    started.SetResult()
                                    release.Wait lifetime.Token
                                    renderer.Render request)
                        )

                    try
                        view.PublishScenario(80, 24, interaction, state false)
                        view.RenderBackdrop(80, 24, interaction, ignore, palette) |> ignore
                        do! started.Task.WaitAsync lifetime.Token
                        let waiting = view.WaitForRenderAsync()
                        let disposal = (view :> IAsyncDisposable).DisposeAsync().AsTask()

                        try
                            do! waiting.WaitAsync lifetime.Token
                        with :? OperationCanceledException when waiting.IsCanceled ->
                            ()

                        Expect.isTrue waiting.IsCanceled "disposal cancels the pending waiter"
                        Expect.isFalse disposal.IsCompleted "the blocked render still owns the worker"
                        release.Set()
                        do! disposal.WaitAsync lifetime.Token
                    finally
                        release.Set()
                }
            testCaseTask "idle companion schedules isolated wakeups instead of a frame loop"
            <| fun () ->
                task {
                    use packs = new Packs()
                    let mutable invalidations = 0

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            fun () -> Interlocked.Increment(&invalidations) |> ignore
                        )

                    view.PublishScenario(80, 24, interaction, state false)
                    do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 3.)
                    view.BeforeFrame() |> ignore
                    let rendered = Volatile.Read(&invalidations)
                    do! Task.Delay 250
                    Expect.equal (Volatile.Read(&invalidations)) rendered "no animation tick before the first blink"
                }
            testCaseTask "the cache cue comes from a scheduled frame and leaves the status text unchanged"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use wakeups = new SemaphoreSlim(0)

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            (fun () -> wakeups.Release() |> ignore),
                            inactivitySleepSeconds = 2.
                        )

                    let snapshot =
                        state false
                        |> act (ClientAction.InsertComposerText "draft")
                        |> QueryResponseFixtures.withCompanion CompanionOptions.defaults

                    let datum () =
                        task {
                            let! backdrop =
                                view.RenderBackdropReadyAsync(
                                    84,
                                    24,
                                    snapshot.interaction.avatar.Value,
                                    ignore,
                                    palette
                                )

                            let cells =
                                TerminalClientView.render
                                    {
                                        columns = 84
                                        lines = 24
                                        palette = palette
                                        pulse = 0
                                        dispatch = ignore
                                        terminalLink = None
                                        nextCompanionDisplay = fun display -> display.Next
                                        nextCompanionCharacter = None
                                        renderAvatar =
                                            Some(fun _ _ _ -> backdrop |> Option.map (fun stage -> stage, None))
                                    }
                                    snapshot
                                |> draw 84 24

                            return String.concat "" [ for col in 0..83 -> cells[col, 23].Text ]
                        }

                    let running =
                        { snapshot with
                            sessions = QueryResponseFixtures.cached [ "main", session true ]
                        }

                    view.PublishScenario(84, 24, interaction, running)
                    view.PublishScenario(84, 24, interaction, snapshot)
                    let! before = datum ()

                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 3.5)

                    while view.Output.Value.Emotion <> DirectorEmotion.Sleepy do
                        do! wakeups.WaitAsync deadline.Token
                        view.PublishScenario(84, 24, interaction, snapshot)

                    let cue = view.Output.Value

                    Expect.equal
                        (cue.Pose, cue.Emote, cue.Gaze)
                        (PoseSlot.Natural, EmoteOverlay.Sweatdrop, DirectorGaze.Composer)
                        "ambient warning while typing"

                    let! after = datum ()
                    Expect.equal after before "the character cue adds no countdown to the datum"
                }
            testCaseTask "closing a long-open panel starts a new idle interval and focus cannot wake sleep"
            <| fun () ->
                task {
                    use packs = new Packs()

                    use invalidated = new SemaphoreSlim(0)

                    use view =
                        new CompanionScenario(
                            Some packs.Directory,
                            (fun () -> invalidated.Release() |> ignore),
                            inactivitySleepSeconds = 0.3
                        )

                    let idle = state false
                    let panel = idle |> act ClientAction.OpenOmniPalette
                    view.PublishScenario(80, 24, interaction, panel)
                    do! Task.Delay 400
                    view.PublishScenario(80, 24, interaction, idle)
                    Expect.equal view.Output.Value.Pose PoseSlot.Natural "closing the panel starts the timer"
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 3.)

                    while view.Output.Value.Pose <> PoseSlot.Doze do
                        do! invalidated.WaitAsync timeout.Token
                        view.PublishScenario(80, 24, interaction, idle)

                    Expect.equal view.Output.Value.Pose PoseSlot.Doze "scheduled sleep after the renewed interval"

                    for focused in [ false; true ] do
                        view.PublishScenario(80, 24, interaction, { idle with windowFocused = focused })
                        Expect.equal view.Output.Value.Pose PoseSlot.Doze "focus cannot wake a sleeping character"

                    view.NotifyUserActivity()
                    view.PublishScenario(80, 24, interaction, idle)
                    Expect.equal view.Output.Value.Pose PoseSlot.Natural "application input wakes immediately"
                }
            testCaseTask "scheduled invalidation faults reach frame preparation and shutdown"
            <| fun () ->
                task {
                    use packs = new Packs()
                    let fired = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let view =
                        new CompanionScenario(
                            Some packs.Directory,
                            (fun () ->
                                fired.TrySetResult() |> ignore
                                raise (InvalidOperationException "timer presentation failed")),
                            inactivitySleepSeconds = 0.05
                        )

                    view.PublishScenario(80, 24, interaction, state false)
                    do! fired.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                    try
                        do! (view :> IAsyncDisposable).DisposeAsync()
                        failtest "shutdown lost the timer callback failure"
                    with :? InvalidOperationException as error ->
                        Expect.equal error.Message "timer presentation failed" "shutdown observes the callback"

                    Expect.throwsT<InvalidOperationException>
                        (fun () -> view.BeforeFrame() |> ignore)
                        "presentation observes the same failure"
                }
            for stop in [ "dispose"; "suspend"; "narrow" ] do
                testCaseTask (stop + " cancels pending wakeups without stray invalidations")
                <| fun () ->
                    task {
                        use packs = new Packs()
                        let mutable invalidations = 0

                        use view =
                            new CompanionScenario(
                                Some packs.Directory,
                                (fun () -> Interlocked.Increment(&invalidations) |> ignore),
                                inactivitySleepSeconds = 0.1
                            )

                        view.PublishScenario(80, 24, interaction, state false)
                        Expect.isTrue view.WakeupScheduled "deadline is armed"

                        match stop with
                        | "dispose" -> do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
                        | "suspend" -> view.Suspend()
                        | _ ->
                            let! stage = renderAsync view interaction (state false) 19 24
                            Expect.isNone stage "native narrow canvas"

                        Expect.isFalse view.WakeupScheduled "deadline cancelled"
                        let afterStop = Volatile.Read(&invalidations)
                        do! Task.Delay 250
                        Expect.equal (Volatile.Read(&invalidations)) afterStop "no late callbacks"
                    }
            testCaseTask "diagnostics show selected pack and acting channels"
            <| fun () ->
                task {
                    use packs = new Packs()
                    use view = new CompanionScenario(Some packs.Directory, ignore)
                    let! _ = renderAsync view interaction (companionState "claude") 80 24
                    Expect.isNone (view.RenderDiagnostics(80, interaction, palette)) "hidden by default"

                    let overlay =
                        view.RenderDiagnostics(80, { interaction with diagnostics = true }, palette)
                        |> Option.get

                    let cells = draw 80 24 overlay

                    let text =
                        [
                            for row in 0..23 -> String.concat "" [ for col in 0..79 -> cells[col, row].Text ]
                        ]
                        |> String.concat "\n"

                    Expect.stringContains text "claude" "pack"
                    Expect.stringContains text "cache" "cache diagnostics"

                    let narrow =
                        view.RenderDiagnostics(30, { interaction with diagnostics = true }, palette)
                        |> Option.get

                    Expect.isLessThanOrEqual (UiMeasure.width narrow) 26 "the narrow overlay fits inside its margins"
                    Expect.equal (UiMeasure.height narrow 30) 3 "diagnostics retain their three lines"
                }
        ]

let private pmxTests =
    testList
        "PMX"
        [
            testCaseTask "PMX diagnostics reserve four columns and keep a one-column minimum"
            <| fun () ->
                task {
                    let options =
                        {
                            Model = "/tmp/test.pmx"
                            Display = AvatarDisplay.Cell CellDisplay.Chars
                            Color = StageColor.Color
                        }

                    use view = new AvatarView(options, new Renderer(), ignore)

                    let avatar =
                        { AvatarInteraction.initial with
                            diagnostics = true
                        }

                    let diagnostics columns =
                        view.RenderDiagnostics(columns, avatar, palette) |> Option.get

                    let width columns = diagnostics columns |> UiMeasure.width

                    Expect.equal (width 20) 16 "a narrow stage keeps the side insets"
                    Expect.equal (width 4) 1 "the overlay keeps a minimum width"

                    let wide = diagnostics 80

                    match wide.Node with
                    | Label(lines, _) ->
                        let contentWidth = lines |> List.map UiLayout.lineWidth |> List.max

                        Expect.equal
                            (UiMeasure.width wide)
                            (min 76 contentWidth)
                            "wide diagnostics fit their content and margins"
                    | _ -> failtest "Expected diagnostic text"

                }
            testCaseTask "agent work resumes a parked avatar"
            <| fun () ->
                task {
                    let renderer = new Renderer()

                    let options =
                        {
                            Model = "/tmp/test.pmx"
                            Display = AvatarDisplay.Cell CellDisplay.Chars
                            Color = StageColor.Color
                        }

                    use view =
                        PmxScenario.Create(options, renderer, ignore, inactivitySleepSeconds = 0.2)

                    let avatar = AvatarInteraction.initial
                    view.PublishScenario(80, 24, avatar, state false)
                    view.Start()
                    do! waitFor "parked" (fun () -> renderer.Requests |> Array.exists _.IsSettledSleep)
                    let before = renderer.Requests.Length
                    view.PublishScenario(80, 24, avatar, state true)
                    do! waitFor "agent wake" (fun () -> renderer.Requests.Length > before)
                    let request = renderer.Requests[before]
                    Expect.equal request.State.Presence AvatarPresence.Awake "thinking wakes the avatar"
                    Expect.equal request.State.PresenceFrom 1.f "thinking wakes from the parked pose"
                    Expect.isTrue request.MotionActive "thinking requests active pacing"
                }
            testCaseTask "static composer gaze returns to calm pacing while camera motion and speech stay active"
            <| fun () ->
                task {
                    let renderer = new Renderer()

                    let options =
                        {
                            Model = "/tmp/test.pmx"
                            Display = AvatarDisplay.Cell CellDisplay.Chars
                            Color = StageColor.Color
                        }

                    use view = new AvatarView(options, renderer, ignore)
                    let avatar = AvatarInteraction.initial
                    let draft = state false |> act (ClientAction.InsertComposerText "draft")
                    view.PublishScenario(80, 24, avatar, draft)
                    view.Start()

                    do!
                        waitFor "composer gaze burst" (fun () ->
                            renderer.Requests
                            |> Array.exists (fun request -> request.State.Gaze.Y < 0.f && request.MotionActive))

                    do!
                        waitFor "calm while the draft remains" (fun () ->
                            renderer.Requests
                            |> Array.filter (fun request -> not request.MotionActive)
                            |> Array.length
                            >= 4)

                    let calm =
                        renderer.Requests |> Array.filter (fun request -> not request.MotionActive)

                    for previous, next in Array.pairwise calm do
                        Expect.isLessThan next.State.Gaze.Y 0.f "the gaze still points at the composer"
                        Expect.isGreaterThan (next.State.Time - previous.State.Time) 0.06 "calm submission cadence"

                    let camera = AvatarInteraction.update (AvatarAction.Drag(24, 2, 1)) avatar
                    view.PublishScenario(80, 24, camera, draft)

                    do!
                        waitFor "camera burst" (fun () ->
                            renderer.Requests
                            |> Array.exists (fun request ->
                                request.State.Yaw = camera.camera.yaw && request.MotionActive))

                    let streaming =
                        receive (ServerFrame.Event(HostEvent.Delta("main", None, false, "new tokens"))) draft

                    view.PublishScenario(80, 24, camera, streaming)

                    do!
                        waitFor "speaking at the active cap" (fun () ->
                            renderer.Requests
                            |> Array.exists (fun request ->
                                request.State.SpeakingUntil > request.State.Time && request.MotionActive))
                }
            testCaseTask "thinking and errors use troubled with an uninterrupted clock across focus reports"
            <| fun () ->
                task {
                    use renderer = new Renderer()

                    let options =
                        {
                            Model = "/tmp/test.pmx"
                            Display = (AvatarDisplay.Cell CellDisplay.Chars)
                            Color = StageColor.Color
                        }

                    use view = new AvatarView(options, renderer, ignore)
                    let avatar = AvatarInteraction.initial
                    view.PublishScenario(80, 24, avatar, state true)
                    view.Start()

                    do!
                        waitFor "thinking" (fun () ->
                            renderer.Requests
                            |> Array.exists (fun r -> r.State.Expression = Expression.Troubled))

                    let failed =
                        state false
                        |> withItems
                            [
                                item
                                    "error"
                                    ItemKind.Notice
                                    ItemState.Complete
                                    "The model request failed: HTTP 500"
                                    None
                            ]

                    let beforeError = renderer.Requests.Length
                    view.PublishScenario(80, 24, avatar, failed)

                    do!
                        waitFor "error notice is troubled" (fun () ->
                            renderer.Requests
                            |> Array.skip beforeError
                            |> Array.exists (fun r ->
                                r.State.Expression = Expression.Troubled
                                && r.State.Gaze = System.Numerics.Vector2.Zero
                                && r.State.Action <> Action.Nod))

                    for focused in [ false; true ] do
                        let previous = renderer.Requests |> Array.last
                        view.PublishScenario(80, 24, avatar, { failed with windowFocused = focused })

                        do!
                            waitFor "another animated frame with the same expression" (fun () ->
                                let current = renderer.Requests |> Array.last

                                current.State.Time > previous.State.Time
                                && current.State.Presence = AvatarPresence.Awake
                                && current.State.Expression = Expression.Troubled
                                && current.Animating)

                }
            testCaseTask "fatigue is continuous and substantial tool completion nods"
            <| fun () ->
                task {
                    use renderer = new Renderer()

                    let options =
                        {
                            Model = "/tmp/test.pmx"
                            Display = (AvatarDisplay.Cell CellDisplay.Chars)
                            Color = StageColor.Color
                        }

                    use view = new AvatarView(options, renderer, ignore)
                    let avatar = AvatarInteraction.initial
                    let snapshot = state true

                    let tired =
                        { snapshot with
                            sessions =
                                QueryResponseFixtures.cached
                                    [
                                        "main",
                                        { session true with
                                            context =
                                                {
                                                    estimated_tokens = Some 900L
                                                    window_tokens = 1000L
                                                }
                                        }
                                    ]
                        }

                    view.PublishScenario(80, 24, avatar, tired)
                    view.Start()

                    do!
                        waitFor "continuous fatigue" (fun () ->
                            renderer.Requests
                            |> Array.exists (fun r -> r.State.Fatigue > 0.45f && r.State.Fatigue < 0.75f))

                    let tools =
                        tired
                        |> withItems
                            [
                                item "one" ItemKind.Tool ItemState.Running "" (Some "read")
                                item "two" ItemKind.Tool ItemState.Running "" (Some "read")
                            ]

                    view.PublishScenario(80, 24, avatar, tools)

                    view.PublishScenario(
                        80,
                        24,
                        avatar,
                        settle tools
                        |> withItems
                            [
                                item "one" ItemKind.Tool ItemState.Complete "" (Some "read")
                                item "two" ItemKind.Tool ItemState.Complete "" (Some "read")
                                item "a" ItemKind.Assistant ItemState.Complete "done" None
                            ]
                    )

                    do!
                        waitFor "substantial nod" (fun () ->
                            renderer.Requests |> Array.exists (fun r -> r.State.Action = Action.Nod))
                }
            testCaseTask "PMX cache and inactivity deadlines elapse below the minimum viewport"
            <| fun () ->
                task {
                    let firstFrameRelease =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use renderer = new Renderer(firstFrameRelease = firstFrameRelease.Task)

                    let options =
                        {
                            Model = "/tmp/test.pmx"
                            Display = AvatarDisplay.Cell CellDisplay.Chars
                            Color = StageColor.Color
                        }

                    let cacheCueMs = 300_000L
                    let asleepMs = 610_000L
                    let mutable elapsedMs = 0L
                    let mutable observeSecondHidden = false

                    let hiddenCapture =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let secondHiddenCapture =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use view =
                        PmxScenario.Create(
                            options,
                            renderer,
                            ignore,
                            inactivitySleepSeconds = 600.,
                            getTimestamp =
                                (fun () ->
                                    let elapsed = Volatile.Read(&elapsedMs)

                                    if elapsed = cacheCueMs then
                                        hiddenCapture.TrySetResult() |> ignore

                                    if elapsed = asleepMs && Volatile.Read(&observeSecondHidden) then
                                        secondHiddenCapture.TrySetResult() |> ignore

                                    elapsed * Stopwatch.Frequency / 1000L)
                        )

                    let avatar = AvatarInteraction.initial
                    let running = AvatarDirectorFixture.advance 0L None (state true)
                    let idle = AvatarDirectorFixture.advance 0L (Some running) (state false)

                    let publishIdleAt elapsed width height =
                        Volatile.Write(&elapsedMs, elapsed)

                        // Cache age uses system ticks; express the same simulated interval in that clock's domain.
                        let origin = Environment.TickCount64 - elapsed

                        let director =
                            { idle.director with
                                lastModelActivityMs = idle.director.lastModelActivityMs |> Option.map ((+) origin)
                            }

                        view.PublishScenario(
                            width,
                            height,
                            avatar,
                            { idle with director = director },
                            advanceSignals = false
                        )

                    view.PublishScenario(80, 24, avatar, running, advanceSignals = false)
                    publishIdleAt 0L 80 24
                    publishIdleAt 0L 19 5
                    Volatile.Write(&elapsedMs, cacheCueMs)
                    view.Start()

                    do! hiddenCapture.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                    Expect.isEmpty renderer.Requests "the unsupported viewport produces no render requests"
                    publishIdleAt cacheCueMs 80 24
                    do! waitFor "first restored frame" (fun () -> not (Array.isEmpty renderer.Requests))
                    let beforeHidden = renderer.Requests.Length
                    let first = renderer.Requests[0]
                    Expect.equal (first.Columns, first.Rows) (80, 24) "the first request uses the restored viewport"
                    let cue = first.State
                    Expect.equal cue.Presence AvatarPresence.Awake "the cache cue precedes inactivity sleep"
                    Expect.equal cue.Expression Expression.Troubled "cache age reached the warning while hidden"
                    Expect.isGreaterThanOrEqual cue.Fatigue 0.65f "the tired expression comes from the cache cue"

                    publishIdleAt cacheCueMs 19 5
                    publishIdleAt asleepMs 19 5

                    // The worker is still inside the first render, so its next capture reads the hidden viewport.
                    Volatile.Write(&observeSecondHidden, true)
                    firstFrameRelease.SetResult()
                    do! secondHiddenCapture.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                    Expect.equal renderer.Requests.Length beforeHidden "hidden interval produces no render requests"

                    publishIdleAt asleepMs 81 24

                    do!
                        waitFor "expanded viewport frame" (fun () ->
                            renderer.Requests |> Array.exists (fun r -> r.Columns = 81))

                    let restored = renderer.Requests |> Array.find (fun r -> r.Columns = 81)

                    Expect.equal
                        renderer.Requests[beforeHidden]
                        restored
                        "the next request is for the restored viewport"

                    Expect.equal restored.State.Presence AvatarPresence.Sleeping "the first restored frame is asleep"
                    Expect.equal restored.State.Expression Expression.Neutral "the cache cue expired while hidden"
                }
        ]


let tests =
    testList "client avatar rendering/unit" [ companionTests; cadenceTests; pmxTests ]
