module Galatea.App.ClientAvatarJourneyTests

open Galatea.App.AvatarDirectorFixture
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.ImageFixture
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

open Galatea.App.ClientAvatarFixture

let private parkedPmx display =
    testCaseTask (sprintf "%O settled sleep parks after acceptance, refreshes once, and wakes on input" display)
    <| fun () ->
        task {
            use settledFrames = new SemaphoreSlim(0)
            let renderer = new Renderer(settledFrames)

            let options =
                {
                    Model = "/tmp/test.pmx"
                    Display = display
                    Color = StageColor.Color
                }

            let mutable invalidations = 0
            let mutable timestamp = 0L

            let advance seconds =
                Interlocked.Add(&timestamp, int64 (seconds * float Stopwatch.Frequency))
                |> ignore

            use view =
                PmxScenario.Create(
                    options,
                    renderer,
                    (fun () -> Interlocked.Increment(&invalidations) |> ignore),
                    inactivitySleepSeconds = 1.5,
                    getTimestamp = (fun () -> Volatile.Read(&timestamp))
                )

            let snapshot = state false

            let avatar =
                { AvatarInteraction.initial with
                    diagnostics = true
                }

            let scrim =
                {
                    Column = 0
                    Row = 0
                    Columns = 2
                    Rows = 2
                    Tint = struct (10uy, 20uy, 30uy)
                    Amount = 0.5
                }

            let diagnosticsParked () =
                let overlay = view.RenderDiagnostics(80, avatar, palette) |> Option.get
                let cells = draw 80 24 overlay

                [
                    for row in 0..23 -> String.concat "" [ for col in 0..79 -> cells[col, row].Text ]
                ]
                |> List.exists (fun line -> line.Contains "parked (0 fps)")

            let assertQuiet () =
                task {
                    let frames = renderer.Requests.Length
                    let redraws = Volatile.Read(&invalidations)
                    do! Task.Delay 100
                    Expect.equal renderer.Requests.Length frames "no further render requests"
                    Expect.equal (Volatile.Read(&invalidations)) redraws "no further redraws"
                }

            let acceptSettled label =
                task {
                    view.BeforeFrame() |> ignore
                    Expect.isFalse (diagnosticsParked ()) "the settled request is in flight"
                    let redraws = Volatile.Read(&invalidations)
                    settledFrames.Release() |> ignore
                    do! waitFor label (fun () -> Volatile.Read(&invalidations) > redraws)
                    view.BeforeFrame() |> ignore
                    Expect.isTrue (diagnosticsParked ()) "the current settled frame has been accepted"
                    do! assertQuiet ()
                }

            view.PublishScenario(80, 24, avatar, snapshot, scrimsFollow = true)
            view.PublishScrims(80, 24, [ scrim ])
            view.Start()
            advance 2.

            do!
                waitFor "sleep ease-in" (fun () ->
                    renderer.Requests
                    |> Array.exists (fun request ->
                        request.State.Presence = AvatarPresence.Sleeping
                        && not request.IsSettledSleep
                        && request.MotionActive))

            advance 2.
            do! waitFor "settled request" (fun () -> renderer.Requests |> Array.exists _.IsSettledSleep)
            do! acceptSettled "settled completion"

            view.PublishScenario(81, 24, avatar, snapshot, scrimsFollow = true)
            view.PublishScenario(80, 24, avatar, snapshot, scrimsFollow = true)
            Expect.isTrue (diagnosticsParked ()) "returning to the accepted viewport keeps its scrims"
            view.PublishScrims(80, 24, [ scrim ])
            do! assertQuiet ()

            let settled = renderer.Requests |> Array.filter _.IsSettledSleep
            Expect.hasLength settled 1 "exactly one settled request before parking"
            Expect.equal (AvatarPresence.sleepWeight settled[0].State) 1.f "the final frame is fully asleep"

            let refresh (change: unit -> Task<unit>) label =
                task {
                    let before = renderer.Requests.Length
                    do! change ()
                    do! waitFor label (fun () -> renderer.Requests.Length > before)
                    do! acceptSettled label
                    let requests = renderer.Requests[before..]
                    Expect.hasLength requests 1 label
                    let request = requests[0]
                    Expect.isTrue request.IsSettledSleep "a presentation update keeps the avatar asleep"
                    Expect.equal request.State.Time settled[0].State.Time "refresh keeps the settled pose"
                    return request
                }

            let resizedScrim = { scrim with Column = 3 }

            let! resized =
                refresh
                    (fun () ->
                        task {
                            view.PublishScenario(81, 24, avatar, snapshot, scrimsFollow = true)
                            view.PublishScenario(81, 24, avatar, snapshot, scrimsFollow = true)
                            view.PublishScrims(80, 24, [ scrim ])
                            Expect.isFalse (diagnosticsParked ()) "resize is awaiting the matching scrims"
                            do! assertQuiet ()
                            view.PublishScrims(81, 24, [ resizedScrim ])
                        })
                    "one resize refresh"

            Expect.equal resized.Columns 81 "the refresh uses the new viewport"
            Expect.equal resized.Scrims [ resizedScrim ] "the refresh includes the resized layout's scrims"

            let monochrome = StageColor.Mono

            let! _ =
                refresh
                    (fun () -> task { view.PublishScenario(81, 24, avatar, snapshot, color = monochrome) })
                    "visual refresh"

            let! _ =
                refresh (fun () -> task { view.PublishScrims(81, 24, [ scrim ]) }) "scrim refresh"

            let camera = AvatarInteraction.update (AvatarAction.Drag(24, 2, 1)) avatar

            let! _ =
                refresh
                    (fun () -> task { view.PublishScenario(81, 24, camera, snapshot, color = monochrome) })
                    "camera refresh"

            view.PublishScenario(19, 24, camera, snapshot, scrimsFollow = true)
            Expect.isTrue (diagnosticsParked ()) "unsupported viewport parks immediately"
            do! assertQuiet ()

            let! restored =
                refresh
                    (fun () ->
                        task {
                            view.PublishScenario(
                                81,
                                24,
                                { camera with uiHidden = true },
                                snapshot,
                                scrimsFollow = true
                            )

                            view.PublishScrims(81, 24, [])
                        })
                    "restored viewport refresh"

            Expect.isEmpty restored.Scrims "empty scrims complete a hidden-UI resize"

            advance 25.
            let parkedAt = renderer.Requests.Length
            view.NotifyUserActivity()
            do! waitFor "wake from park" (fun () -> renderer.Requests.Length > parkedAt)
            let waking = renderer.Requests[parkedAt]
            Expect.equal waking.State.Presence AvatarPresence.Awake "input wakes"
            Expect.equal waking.State.PresenceFrom 1.f "wake starts from the settled blend"
            Expect.isTrue waking.MotionActive "wake uses active pacing"
            Expect.equal waking.State.PresenceStart settled[0].State.Time "wake starts at the parked pose time"
            Expect.equal waking.State.Time settled[0].State.Time "the first wake sample retains the parked phase"

            advance 1.3

            do!
                waitFor "calm again after waking" (fun () ->
                    let request = renderer.Requests |> Array.last
                    request.State.Presence = AvatarPresence.Awake && not request.MotionActive)

            let awake = renderer.Requests |> Array.last
            Expect.equal (AvatarPresence.sleepWeight awake.State) 0.f "wake finishes before calm pacing resumes"
        }

let private journeys =
    testList
        "e2e"
        [
            testCaseTask "discovery warnings allow sleep and clear only their own progress after recovery"
            <| fun () ->
                task {
                    use packs = new Packs()
                    ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                    let broken = Path.Combine(packs.Directory, "broken")
                    Directory.CreateDirectory broken |> ignore
                    let terminal = TestPresentation(width = 84, height = 24)
                    use peer = new ClientConnectionFixture()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                    let recovered =
                        TaskCompletionSource<ClientFeedback>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable snapshot = fun () -> Unchecked.defaultof<ClientSnapshot>

                    let observe (frame: UiFrameTiming * PresentedLayout) =
                        terminal.CommitFrame frame
                        let state = snapshot ()

                        if state.companionPacks |> List.exists (fun pack -> pack.Id = "qwen") then
                            recovered.TrySetResult state.feedback |> ignore

                    let owner =
                        ClientRuntime.ClientRun(
                            terminal.Device,
                            (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                            Some packs.Preferences,
                            packs.Root,
                            "main",
                            peer.Connection,
                            lifetime.Token,
                            (fun _ _ -> failtest "PMX is disabled"),
                            frameCommitted = observe
                        )

                    snapshot <- fun () -> owner.State
                    let running = owner.Run(terminal.Attach, Seq.empty)
                    let ui = terminal.App.Value

                    let reload () =
                        task {
                            let! accepted =
                                ui.PostAsync((fun () -> owner.Act ClientAction.ReloadSettings), lifetime.Token)

                            Expect.isTrue accepted "client accepts the rescan"
                        }

                    let exercise () =
                        task {
                            do! terminal.WaitFor("broken:", lifetime.Token)
                            let snapshot = owner.State
                            let warning = snapshot.feedback.progress |> Option.get
                            Expect.equal warning.severity NoticeSeverity.Attention "discovery is attention"
                            Expect.isEmpty snapshot.feedback.conditions "discovery raises no condition"

                            let input =
                                AvatarDirectorBridge.observe 301000L 301. 0 301. 300. (DirectorInput.project snapshot)

                            Expect.isFalse input.HasError "the director sees a healthy session"
                            let output, _ = AvatarDirector.step input AvatarDirector.initial
                            Expect.equal output.Pose PoseSlot.Doze "the warning does not prevent inactivity sleep"

                            Directory.Delete broken
                            do! reload ()

                            do!
                                waitFor "recovery clears discovery progress" (fun () ->
                                    owner.State.feedback.progress.IsNone)

                            Directory.CreateDirectory broken |> ignore
                            do! reload ()

                            do!
                                waitFor "the warning is reported again" (fun () ->
                                    owner.State.feedback.progress = Some warning)

                            let! accepted =
                                ui.PostAsync(
                                    (fun () -> owner.Act(ClientAction.Progress "Other progress")),
                                    lifetime.Token
                                )

                            Expect.isTrue accepted "client accepts independent progress"
                            Directory.Delete broken
                            packs.Add "qwen"
                            do! reload ()
                            let! feedback = recovered.Task.WaitAsync lifetime.Token
                            Expect.equal feedback.transient (Some "Other progress") "recovery preserves newer progress"
                        }

                    let cleanup () =
                        task {
                            lifetime.Cancel()
                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                        }

                    do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
                }
            testCaseTask "hidden stage can switch before the first frame and click to wrap once ready"
            <| fun () ->
                task {
                    use packs = new Packs()
                    packs.Add("claude", Colors.mediumSeaGreen)
                    ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                    let terminal = TestPresentation(width = 84, height = 24)
                    use peer = new ClientConnectionFixture()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                    use release = new ManualResetEventSlim(false)

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let atlas =
                        lazy
                            (started.SetResult()

                             if not (release.Wait(TimeSpan.FromSeconds 10.)) then
                                 failtest "atlas was not released"

                             CompanionEncoder.packagedAtlas.Value)

                    let owner =
                        ClientRuntime.ClientRun(
                            terminal.Device,
                            (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                            Some packs.Preferences,
                            packs.Root,
                            "main",
                            peer.Connection,
                            lifetime.Token,
                            (fun _ _ -> failtest "PMX is disabled"),
                            companionGlyphAtlas = atlas,
                            frameCommitted = terminal.CommitFrame
                        )

                    let running = owner.Run(terminal.Attach, Seq.empty)

                    let waitForCharacter id =
                        task {
                            do!
                                waitFor $"selected character %s{id}" (fun () ->
                                    (DirectorInput.resolveCompanion owner.State |> Option.map _.Id) = Some id)

                            Expect.equal
                                (ClientPreferences.load packs.Preferences |> ok).companion.Mode
                                (CompanionMode.Character id)
                                "character selection persisted"
                        }

                    let waitForArtwork id color =
                        waitFor $"ready artwork for %s{id}" (fun () ->
                            terminal.Cell(42, 12)
                            |> Option.exists (fun cell -> cell.Background = Nullable color))

                    let exercise () =
                        task {
                            do! started.Task.WaitAsync lifetime.Token
                            let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                            terminal.Push "\u001bv"
                            do! terminal.WaitFor("[Tab next]", lifetime.Token)
                            do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)

                            let cell = terminal.Cell(42, 12).Value
                            let struct (struct (r, g, b), _) = TerminalTheme.stageColors palette
                            Expect.equal cell.Text " " "cold companion stage has no art"
                            Expect.equal cell.Background (Nullable(TestColor.FromRgb(r, g, b))) "cold stage uses RGB"
                            terminal.Push "\t"
                            do! waitForCharacter "claude"
                            release.Set()

                            do! waitForArtwork "claude" (TestColor.FromRgb(60uy, 179uy, 113uy))

                            do! terminal.ClickControl("stage.next", lifetime.Token)
                            do! waitForCharacter "deepseek"
                            do! waitForArtwork "deepseek" (TestColor.FromRgb(255uy, 127uy, 80uy))
                            Expect.isTrue owner.State.interaction.avatar.Value.uiHidden "switches preserve hidden UI"
                        }

                    let cleanup () =
                        task {
                            release.Set()
                            lifetime.Cancel()
                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                        }

                    do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
                }
            testCaseTask "runtime joins remaining tasks when companion disposal faults"
            <| fun () ->
                task {
                    use packs = new Packs()
                    ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                    let terminal = TestPresentation(width = 84, height = 24)
                    use peer = new ClientConnectionFixture()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let failure = InvalidOperationException "unexpected companion atlas failure"

                    let joined =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let closed =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let connection =
                        { new IClientConnection with
                            member _.Read token =
                                task {
                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                        return None
                                    finally
                                        joined.SetResult()
                                }

                            member _.Send(request, token) = peer.Connection.Send(request, token)
                            member _.Reconnect token = peer.Connection.Reconnect token

                            member _.Close() =
                                closed.SetResult()
                                peer.Connection.Close()
                        }

                    let owner =
                        ClientRuntime.ClientRun(
                            terminal.Device,
                            (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                            Some packs.Preferences,
                            packs.Root,
                            "main",
                            connection,
                            lifetime.Token,
                            (fun _ _ -> failtest "PMX is disabled"),
                            companionGlyphAtlas = lazy (raise failure)
                        )

                    try
                        do! owner.Run(terminal.Attach, Seq.empty).WaitAsync(TimeSpan.FromSeconds 5.)
                        failtest "runtime should report the render failure"
                    with :? InvalidOperationException as error ->
                        Expect.isTrue (obj.ReferenceEquals(error, failure)) "runtime retains the original fault"

                    Expect.isFalse lifetime.IsCancellationRequested "shutdown leaves the caller's token alone"
                    Expect.isTrue joined.Task.IsCompleted "the receive loop is joined"
                    Expect.isTrue closed.Task.IsCompleted "the initial connection is closed"
                }
            testCaseTask "hidden Braille survives a failed Chars atlas and cycles to Pixel"
            <| fun () ->
                task {
                    use packs = new Packs()
                    let defaults = ClientPreferences.defaults

                    let preferences =
                        { defaults with
                            companion =
                                { defaults.companion with
                                    Display = CellDisplay.Braille
                                }
                        }

                    ClientPreferences.save packs.Preferences preferences |> ok
                    let terminal = TestPresentation(width = 84, height = 24)
                    use peer = new ClientConnectionFixture()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                    let brokenAtlas =
                        CompanionEncoder.atlas (fun () -> GlyphCatalog.read (Path.Combine(packs.Root, "missing.bin")))

                    let firstNativePalette =
                        TaskCompletionSource<TerminalPalette>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let avatarIs display hidden (snapshot: ClientSnapshot) =
                        snapshot.interaction.avatar
                        |> Option.exists (fun interaction ->
                            snapshot.stageDisplay = StageDisplay.Companion display
                            && interaction.uiHidden = hidden)

                    let render (inputs: TerminalClientView.FrameInputs) snapshot =
                        if inputs.renderAvatar.IsNone && avatarIs CellDisplay.Chars true snapshot then
                            firstNativePalette.TrySetResult inputs.palette |> ignore

                        TerminalClientView.prepare inputs snapshot

                    let owner =
                        ClientRuntime.ClientRun(
                            terminal.Device,
                            (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                            Some packs.Preferences,
                            packs.Root,
                            "main",
                            peer.Connection,
                            lifetime.Token,
                            (fun _ _ -> failtest "PMX is disabled"),
                            companionGlyphAtlas = brokenAtlas,
                            render = render,
                            frameCommitted = terminal.CommitFrame
                        )

                    let running = owner.Run(terminal.Attach, Seq.empty)

                    let exercise () =
                        task {
                            let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                            terminal.Push "\u001bv"
                            do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)
                            terminal.Push "m"
                            do! terminal.WaitFor("Companion chars unavailable", lifetime.Token)
                            do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)

                            Expect.isTrue
                                (avatarIs CellDisplay.Chars true owner.State)
                                "atlas failure preserves the hidden stage"

                            Expect.isTrue (terminal.ScreenContains "[Esc show UI]") "restore remains visible"

                            Expect.equal
                                (ClientPreferences.load packs.Preferences |> ok).companion.Display
                                CellDisplay.Chars
                                "failed atlas leaves the saved Chars choice"

                            let! actual = firstNativePalette.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                            Expect.equal
                                actual
                                (TerminalTheme.createForBackground None)
                                "the first fallback uses the native palette"

                            terminal.Push "m"

                            do!
                                waitFor "Pixel selected with UI hidden" (fun () ->
                                    avatarIs CellDisplay.Pixel true owner.State)

                            do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, lifetime.Token)

                            Expect.equal
                                (ClientPreferences.load packs.Preferences |> ok).companion.Display
                                CellDisplay.Pixel
                                "working fallback persisted"

                            terminal.Push "m"

                            do!
                                waitFor "Braille remains available" (fun () ->
                                    avatarIs CellDisplay.Braille true owner.State)

                            Expect.equal
                                (ClientPreferences.load packs.Preferences |> ok).companion.Display
                                CellDisplay.Braille
                                "display cycles between working modes"
                        }

                    let cleanup () =
                        task {
                            lifetime.Cancel()
                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                        }

                    do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
                }
            testCaseTask "uncached image failure reaches the runtime notice and native canvas"
            <| fun () ->
                task {
                    use packs = new Packs()
                    Directory.CreateDirectory(Path.Combine(packs.Directory, "broken")) |> ignore

                    ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok

                    let terminal = TestPresentation(width = 84, height = 24)
                    use peer = new ClientConnectionFixture()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                    let owner =
                        ClientRuntime.ClientRun(
                            terminal.Device,
                            (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                            Some packs.Preferences,
                            packs.Root,
                            "main",
                            peer.Connection,
                            lifetime.Token,
                            (fun _ _ -> failtest "PMX is disabled"),
                            frameCommitted = terminal.CommitFrame
                        )

                    let running = owner.Run(terminal.Attach, Seq.empty)

                    let exercise () =
                        task {
                            do! terminal.WaitFor("broken:", lifetime.Token)
                            let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                            terminal.Push "\u001bv"
                            do! terminal.WaitFor("[m display]", lifetime.Token)

                            do!
                                waitFor "pickable character before deleting a pose" (fun () ->
                                    terminal.Cell(42, 12)
                                    |> Option.exists (fun cell ->
                                        cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))))

                            File.Delete(Path.Combine(packs.Directory, "deepseek", "proud.png"))
                            terminal.Push "\u001b[<0;43;13M\u001b[<0;43;13m"
                            do! terminal.WaitFor("Companion disabled (deepseek):", lifetime.Token)

                            let failed =
                                AvatarDirectorBridge.observe 0L 0. 0 0. 300. (DirectorInput.project owner.State)

                            Expect.isTrue failed.HasError "the render failure reaches the director"

                            Expect.isFalse (terminal.ScreenContains "❯ ") "the asset failure keeps viewing mode"

                            let cell = terminal.Cell(42, 12) |> Option.get

                            Expect.notEqual
                                cell.Background
                                (Nullable(TestColor.FromRgb(255uy, 127uy, 80uy)))
                                "native canvas replaces cached companion"

                            do! terminal.WaitFor("[Tab next]", lifetime.Token)
                            terminal.Push "\t"

                            do!
                                waitFor "fallback Tab persists a healthy pack" (fun () ->
                                    let preferences = ClientPreferences.load packs.Preferences |> ok
                                    preferences.companion.Mode = CompanionMode.Character "claude")

                            do!
                                waitFor "healthy character replaces the fallback" (fun () ->
                                    terminal.Cell(42, 12)
                                    |> Option.exists (fun cell ->
                                        cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))))

                            let recovered = owner.State
                            Expect.isEmpty recovered.feedback.conditions "Tab clears the previous render failure"

                            let input =
                                AvatarDirectorBridge.observe 0L 0. 0 0. 300. (DirectorInput.project recovered)

                            Expect.isFalse input.HasError "the healthy character sees no error"

                            do! terminal.WaitForNoBounds("stage.next", lifetime.Token)
                            do! terminal.ClickControl("stage.restore", lifetime.Token)
                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                        }

                    let cleanup () =
                        task {
                            lifetime.Cancel()
                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                        }

                    do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
                }
            testCaseTask "runtime switches between companion and PMX and releases each renderer"
            <| fun () ->
                task {
                    use packs = new Packs()
                    ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                    let model = Path.Combine(packs.Root, "fixture.pmx")
                    File.WriteAllText(model, "synthetic injected renderer")
                    let terminal = TestPresentation(width = 84, height = 24)
                    use peer = new ClientConnectionFixture()
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                    let renderers = ConcurrentQueue<Renderer>()

                    let create options invalidate =
                        let renderer = new Renderer()
                        renderers.Enqueue renderer
                        new AvatarView(options, renderer, invalidate)

                    let owner =
                        ClientRuntime.ClientRun(
                            terminal.Device,
                            (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                            Some packs.Preferences,
                            packs.Root,
                            "main",
                            peer.Connection,
                            lifetime.Token,
                            create,
                            frameCommitted = terminal.CommitFrame
                        )

                    let running = owner.Run(terminal.Attach, Seq.empty)
                    let ui = terminal.App.Value

                    let invoke action =
                        task {
                            let completion =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let! accepted =
                                ui.PostAsync(
                                    (fun () ->
                                        try
                                            action ()
                                            completion.TrySetResult() |> ignore
                                        with error ->
                                            completion.TrySetException error |> ignore),
                                    lifetime.Token
                                )

                            Expect.isTrue accepted "client accepts settings action"
                            do! completion.Task.WaitAsync lifetime.Token
                        }

                    let choose value =
                        task {
                            do!
                                invoke (fun () ->
                                    owner.Act(ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                                    owner.Act(ClientAction.BrowseSetting(FormField.Avatar AvatarSettingField.Model)))

                            do! terminal.WaitFor("fixture.pmx", lifetime.Token)
                            do! terminal.WaitForFocusedMetric(PathPicker.listKey.terminalKey, lifetime.Token)

                            do!
                                invoke (fun () ->
                                    owner.Act(
                                        ClientAction.PanelMessage(
                                            owner.State.panel.Value.scope,
                                            PanelMsg.PathPicker(
                                                if value = "" then
                                                    PathPickerAction.Clear
                                                else
                                                    PathPickerAction.Activate value
                                            )
                                        )
                                    ))

                            let expected = if value = "" then None else Some value

                            do!
                                waitFor "preferences saved" (fun () ->
                                    let actual =
                                        (ClientPreferences.load packs.Preferences |> ok).avatar |> Option.map _.Model

                                    actual = expected)

                            do! invoke (fun () -> owner.Act(ClientAction.Escape))
                        }

                    let exercise () =
                        task {
                            let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                            do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                            do! terminal.WaitFor("[m display]", lifetime.Token)

                            for round in 1..2 do
                                do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
                                do! choose model

                                do!
                                    waitFor "PMX rendering" (fun () ->
                                        renderers.Count = round
                                        && (renderers.ToArray() |> Array.item (round - 1)).Requests.Length > 0)

                                do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                                do! terminal.WaitFor("[Tab view]", lifetime.Token)

                                do!
                                    waitFor "PMX stage replaces companion color" (fun () ->
                                        terminal.Cell(42, 12)
                                        |> Option.exists (fun cell ->
                                            cell.Background = Nullable(TestColor.FromRgb(0uy, 0uy, 0uy))))

                                do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
                                do! choose ""

                                do!
                                    waitFor "PMX released" (fun () ->
                                        (renderers.ToArray() |> Array.item (round - 1)).Disposals = 1)

                                let previous = renderers.ToArray()[round - 1]
                                let count = previous.Requests.Length
                                do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                                do! terminal.WaitFor("[m display]", lifetime.Token)

                                do!
                                    waitFor "companion color restored" (fun () ->
                                        terminal.Cell(42, 12)
                                        |> Option.exists (fun cell ->
                                            cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))))

                                do! Task.Delay 100
                                Expect.equal previous.Requests.Length count "retired PMX stops rendering"
                                Expect.equal previous.LateRequests 0 "zero rendering after disposal"

                            return ()
                        }

                    let cleanup () =
                        task {
                            lifetime.Cancel()
                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                        }

                    do! Galatea.TestSupport.withAsyncCleanup exercise cleanup

                    for renderer in renderers do
                        Expect.equal renderer.Disposals 1 "renderer released exactly once"
                        Expect.equal renderer.LateRequests 0 "no leaked rendering"
                }
            testCaseTask "companion shortcuts save display and color through Config, resize, and restart"
            <| fun () ->
                task {
                    use packs = new Packs()

                    ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok

                    let background = 245uy, 241uy, 233uy

                    let presentation =
                        TestPresentation(width = 80, height = 24, background = background, kitty = true, sixel = true)

                    use peer = new ClientConnectionFixture()
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                    let running =
                        TerminalClient.runWithPreferences
                            presentation.Device
                            presentation.Attachments
                            (fun _ -> Ok())
                            (Some packs.Preferences)
                            packs.Root
                            "main"
                            peer.Connection
                            cancellation.Token

                    let stage = AvatarControl.Stage.key

                    let exercise () =
                        task {
                            let! _ = presentation.WaitForBounds(stage, cancellation.Token)
                            let! startup = peer.ReadRequest cancellation.Token

                            match startup with
                            | Request.Settings(id, SettingsRequest.Get _) ->
                                do!
                                    peer.Notify(
                                        ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.unconfigured)),
                                        cancellation.Token
                                    )
                            | other -> failtestf "Expected startup settings request, got %O" other

                            let setupHint = "! No model configured · Enter or /setup"
                            do! presentation.WaitFor(setupHint, cancellation.Token)

                            let isChars cell =
                                cell.Text = " "
                                && cell.Background = Nullable(TestColor.FromRgb(255uy, 127uy, 80uy))

                            let! frame, datum =
                                presentation.WaitForFrame(
                                    "Chars flat art and supporting status",
                                    (fun frame ->
                                        frame.Bounds "footer.supporting"
                                        |> Option.filter (fun _ -> frame.Cell(40, 12) |> Option.exists isChars)
                                        |> Option.map (fun datum -> frame, datum)),
                                    cancellation.Token
                                )

                            let rows = frame.Screen.Split('\n')
                            Expect.stringContains rows[datum.Y] setupHint "the datum offers setup over the companion"
                            Expect.isFalse (frame.ScreenContains "◇ Galatea") "the companion has no landing title"

                            Expect.isFalse
                                (frame.ScreenContains "No model configured. …standing by.")
                                "the setup callout leaves the character visible"

                            do! presentation.TabToMetric("footer.details", cancellation.Token)

                            do!
                                presentation.ClickControl(
                                    stage,
                                    cancellation.Token,
                                    whenFrame =
                                        (fun frame ->
                                            frame.FocusedNode
                                            |> Option.exists (fun node -> node.MetricName = "footer.details"))
                                )

                            do! presentation.WaitForFocusedMetric(ComposerControl.Editor.key, cancellation.Token)
                            presentation.Push "\r"
                            do! presentation.WaitFor("◇ Galatea", cancellation.Token)
                            presentation.Push "\u001b"
                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                            presentation.Push "\u001bv"
                            do! presentation.WaitFor("[c color]", cancellation.Token)
                            Expect.isTrue (presentation.ScreenContains "c color") "2D shows the color shortcut"

                            let stageAt columns =
                                presentation.Bounds stage
                                |> Option.exists (fun bounds -> bounds.Width = columns)

                            for columns, expected, absent in
                                [ 20, "Esc show UI", "m display"; 30, "m display", "c color" ] do
                                presentation.Resize(columns, 24)
                                do! presentation.WaitFor(expected, cancellation.Token)

                                do!
                                    waitFor $"compact stage hints at %d{columns} columns" (fun () ->
                                        stageAt columns
                                        && presentation.ScreenContains expected
                                        && not (presentation.ScreenContains absent))

                            presentation.Resize(80, 24)

                            do!
                                waitFor "full stage hints" (fun () ->
                                    stageAt 80 && presentation.ScreenContains "[c color]")

                            Expect.isFalse (presentation.ScreenContains "Arrows orbit") "2D has no orbit hint"
                            Expect.isFalse (presentation.ScreenContains "± zoom") "2D has no zoom hint"
                            let center () = presentation.Cell(40, 12)

                            let isDot cell =
                                let code = Char.ConvertToUtf32(cell.Text, 0)
                                code >= 0x2801 && code <= 0x28ff

                            let saved () =
                                (ClientPreferences.load packs.Preferences |> ok).companion

                            presentation.Push "m"

                            do!
                                waitFor "Pixel half blocks" (fun () ->
                                    center () |> Option.exists (fun cell -> cell.Text = "▀"))

                            Expect.equal (saved ()).Display CellDisplay.Pixel "Pixel saved before rendering"
                            presentation.Push "m"
                            do! waitFor "Braille sprite-colored dots" (fun () -> center () |> Option.exists isDot)
                            let braille = center () |> Option.get
                            Expect.equal (saved ()).Display CellDisplay.Braille "Braille saved before rendering"

                            let expectedBackdrop =
                                match (TerminalTheme.createForBackground (Some background)).RecessedWell with
                                | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
                                | color -> failtestf "Expected a light RGB backdrop, got %O" color

                            Expect.equal
                                braille.Background
                                expectedBackdrop
                                "light terminal palette reaches the live companion"

                            let backup = Path.Combine(packs.Root, "saved-tui.json")
                            File.Move(packs.Preferences, backup)
                            Directory.CreateDirectory(packs.Preferences) |> ignore

                            try
                                presentation.Push "\u001b[99;2u"
                                do! presentation.WaitFor("Preferences path is a directory.", cancellation.Token)
                                do! presentation.WaitForFocusedMetric(stage, cancellation.Token)

                                Expect.equal
                                    (center () |> Option.get).Foreground
                                    braille.Foreground
                                    "failed save leaves the rendered color"
                            finally
                                Directory.Delete packs.Preferences
                                File.Move(backup, packs.Preferences)

                            presentation.Push "\u001b[99;2u"

                            do!
                                waitFor "Mono theme-colored dots" (fun () ->
                                    center ()
                                    |> Option.exists (fun cell ->
                                        cell.Text = braille.Text && cell.Foreground <> braille.Foreground))

                            Expect.equal (saved ()).Display CellDisplay.Braille "color keeps geometry"
                            Expect.equal (saved ()).Color StageColor.Mono "Mono persisted before rendering"

                            let assertCellOutput () =
                                Expect.isFalse (presentation.Output.Contains "\u001b_Ga=T") "no Kitty frame"
                                Expect.isFalse (presentation.Output.Contains "\u001bP0;1;0q") "no Sixel frame"

                            assertCellOutput ()
                            presentation.Push "\u001bv"
                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                            presentation.Push "/config\r"
                            do! presentation.WaitFor("◇ Config", cancellation.Token)

                            do!
                                presentation.WaitForFocusedMetric(
                                    PanelList.SettingsFields.terminalKey,
                                    cancellation.Token
                                )


                            presentation.Push "/Companion"
                            do! presentation.WaitFor("Companion display", cancellation.Token)
                            do! presentation.WaitFor("Companion color", cancellation.Token)
                            do! presentation.WaitFor("Companion emotes", cancellation.Token)
                            Expect.isTrue (presentation.ScreenContains "‹ braille ›") "Config reflects shortcut display"
                            Expect.isTrue (presentation.ScreenContains "‹ mono ›") "Config reflects shortcut color"
                            presentation.Push "\u001b[B"

                            do!
                                presentation.WaitForFocusedMetric(
                                    PanelList.SettingsFields.terminalKey,
                                    cancellation.Token
                                )

                            do!
                                waitFor "Companion row selected" (fun () ->
                                    presentation.FocusedListItem
                                    |> Option.exists (fun row ->
                                        row.Contains("Companion")
                                        && not (
                                            row.Contains("display") || row.Contains("emotes") || row.Contains("color")
                                        )))

                            presentation.Push "\u001b[C"

                            do!
                                waitFor "character saved" (fun () ->
                                    (ClientPreferences.load packs.Preferences |> ok).companion.Mode =
                                        CompanionMode.Character "claude")

                            presentation.Push "\u001b[B"

                            for display in
                                [ CellDisplay.Chars; CellDisplay.Pixel; CellDisplay.Braille; CellDisplay.Chars ] do
                                presentation.Push "\u001b[C"

                                do!
                                    waitFor $"%s{display.Key} display saved" (fun () ->
                                        (saved ()).Display = display
                                        && presentation.ScreenContains $"‹ %s{display.Key} ›")

                            presentation.Push "\u001b[B"

                            do!
                                waitFor "color row selected" (fun () ->
                                    presentation.FocusedListItem
                                    |> Option.exists (fun row -> row.Contains "Companion color"))

                            presentation.Push "\u001b[C"

                            do!
                                waitFor "Color saved" (fun () ->
                                    (saved ()).Color = StageColor.Color && presentation.ScreenContains "‹ color ›")

                            presentation.Push "\u001b[C"

                            do!
                                waitFor "Mono saved again" (fun () ->
                                    (saved ()).Color = StageColor.Mono && presentation.ScreenContains "‹ mono ›")

                            presentation.Push "\u001b[B\u001b[C"

                            do!
                                waitFor "emotes saved" (fun () ->
                                    not (ClientPreferences.load packs.Preferences |> ok).companion.Emotes)

                            presentation.Push "\u001b"

                            do!
                                waitFor "Config filter cleared" (fun () ->
                                    not (presentation.ScreenContains "[Esc Clear filter]"))

                            presentation.Push "\u001b"
                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                            presentation.Resize(19, 24)
                            do! presentation.WaitForNoBounds(stage, cancellation.Token)

                            Expect.isFalse
                                (presentation.ScreenContains "Esc show UI")
                                "native UI survives narrow resize"

                            presentation.Resize(80, 24)
                            let! _ = presentation.WaitForBounds(stage, cancellation.Token)
                            assertCellOutput ()

                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                            presentation.Push "\u001bv"
                            do! presentation.WaitForFocusedMetric(stage, cancellation.Token)
                            let beforePaste = saved ()
                            presentation.Push "\u001b[200~mcMC\u001b[201~ \r\u0010\u001bp"
                            presentation.Resize(19, 24)
                            do! presentation.WaitFor("[Esc show UI]", cancellation.Token)
                            do! waitFor "narrow hidden stage" (fun () -> stageAt 19)

                            Expect.isFalse (presentation.ScreenContains "❯ ") "narrow resize keeps the stage hidden"

                            presentation.Resize(80, 24)
                            do! waitFor "stage restored to 80 columns" (fun () -> stageAt 80)
                            Expect.equal (saved ()).Color beforePaste.Color "paste leaves color alone"
                            Expect.equal (saved ()).Display beforePaste.Display "paste leaves display alone"
                            presentation.Push "m"

                            do!
                                waitFor "Pixel saved from the hidden stage" (fun () ->
                                    (saved ()).Display = CellDisplay.Pixel)
                        }

                    let cleanup () =
                        task {
                            cancellation.Cancel()
                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                        }

                    do! Galatea.TestSupport.withAsyncCleanup exercise cleanup

                    let restarted = TestPresentation(width = 80, height = 24, background = background)
                    use restartedPeer = new ClientConnectionFixture()
                    use restartedLifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let restartedRun =
                        TerminalClient.runWithPreferences
                            restarted.Device
                            restarted.Attachments
                            (fun _ -> Ok())
                            (Some packs.Preferences)
                            packs.Root
                            "main"
                            restartedPeer.Connection
                            restartedLifetime.Token

                    do!
                        Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    let! _ = restarted.WaitForBounds(stage, restartedLifetime.Token)

                                    do!
                                        waitFor "Pixel restored on restart" (fun () ->
                                            restarted.Cell(40, 12) |> Option.exists (fun cell -> cell.Text = "▀"))

                                    restarted.Push "/config\r"

                                    do!
                                        restarted.WaitForFocusedMetric(
                                            PanelList.SettingsFields.terminalKey,
                                            restartedLifetime.Token
                                        )


                                    restarted.Push "/Companion"
                                    do! restarted.WaitFor("‹ pixel ›", restartedLifetime.Token)
                                    do! restarted.WaitFor("‹ mono ›", restartedLifetime.Token)
                                })
                            (fun () ->
                                task {
                                    restartedLifetime.Cancel()
                                    do! restartedRun.WaitAsync(TimeSpan.FromSeconds 5.)
                                })
                }
        ]


let tests =
    testList
        "client avatar journeys"
        [
            testList
                "unit"
                [
                    parkedPmx AvatarDisplay.Kitty
                    parkedPmx AvatarDisplay.Sixel
                    testCaseTask "idle companion async disposal completes and is idempotent"
                    <| fun () ->
                        task {
                            let view = new CompanionScenario(None, ignore, discoverOnCreate = false)
                            let first = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                            let second = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                            Expect.isTrue (obj.ReferenceEquals(first, second)) "both callers await the same cleanup"
                            do! first.WaitAsync(TimeSpan.FromSeconds 5.)
                            do! second
                            do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
                        }
                    testCaseTask "concurrent companion async disposal shares cleanup"
                    <| fun () ->
                        task {
                            use view = new CompanionScenario(None, ignore, discoverOnCreate = false)

                            let! disposals =
                                [|
                                    for _ in 1..8 -> Task.Run(fun () -> (view :> IAsyncDisposable).DisposeAsync())
                                |]
                                |> Task.WhenAll

                            let cleanup = disposals[0].AsTask()

                            for disposal in disposals do
                                Expect.isTrue
                                    (obj.ReferenceEquals(cleanup, disposal.AsTask()))
                                    "all callers share cleanup"

                            do! cleanup.WaitAsync(TimeSpan.FromSeconds 5.)
                            do! (view :> IAsyncDisposable).DisposeAsync().AsTask()
                        }
                    testCaseTask "companion async disposal propagates worker faults and cancels wakeups"
                    <| fun () ->
                        task {
                            use packs = new Packs()
                            let failure = InvalidOperationException "unexpected companion render failure"
                            use release = new ManualResetEventSlim(false)

                            let view =
                                new CompanionScenario(
                                    Some packs.Directory,
                                    ignore,
                                    renderFrame =
                                        (fun _ ->
                                            if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                                failtest "render was not released"

                                            raise failure)
                                )

                            let dispose () =
                                (view :> IAsyncDisposable).DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.)

                            let exercise () =
                                task {
                                    view.PublishScenario(80, 24, interaction, state false)
                                    Expect.isTrue view.WakeupScheduled "a pending timer must be released"
                                    view.RenderBackdrop(80, 24, interaction, ignore, palette) |> ignore
                                    release.Set()

                                    try
                                        do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                                        failtest "render should fail"
                                    with :? InvalidOperationException as error ->
                                        Expect.isTrue
                                            (obj.ReferenceEquals(error, failure))
                                            "original render failure reaches waiters"

                                    for _ in 1..2 do
                                        try
                                            do! dispose ()
                                            failtest "disposal should propagate the worker failure"
                                        with :? InvalidOperationException as error ->
                                            Expect.isTrue
                                                (obj.ReferenceEquals(error, failure))
                                                "cleanup retains the original fault"

                                    Expect.isFalse
                                        view.WakeupScheduled
                                        "faulted worker cleanup cancels its pending timer"
                                }

                            do!
                                Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                                    task {
                                        release.Set()

                                        try
                                            do! dispose ()
                                        with error when obj.ReferenceEquals(error, failure) ->
                                            ()
                                    })
                        }
                    testCaseTask "companion disposal drains an in-flight cold render before releasing bitmaps"
                    <| fun () ->
                        task {
                            use packs = new Packs()
                            use release = new ManualResetEventSlim(false)

                            let started =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let atlas =
                                lazy
                                    (started.SetResult()

                                     if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                         failtest "cold atlas was not released"

                                     CompanionEncoder.packagedAtlas.Value)

                            use view = new CompanionScenario(Some packs.Directory, ignore, glyphAtlas = atlas)

                            try
                                view.PublishScenario(80, 24, interaction, state false)
                                expectPlaceholder 80 24 (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                                do! started.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                let disposal = (view :> IAsyncDisposable).DisposeAsync().AsTask()
                                Expect.isFalse disposal.IsCompleted "dispose waits for the active render"
                                release.Set()
                                do! disposal.WaitAsync(TimeSpan.FromSeconds 5.)

                                Expect.isNone
                                    (view.RenderBackdrop(80, 24, interaction, ignore, palette))
                                    "drained view has no frame"
                            finally
                                release.Set()
                        }
                ]
            journeys
        ]
