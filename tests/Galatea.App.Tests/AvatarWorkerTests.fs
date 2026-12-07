module Galatea.App.AvatarWorkerTests

open System
open System.Buffers
open System.Buffers.Binary
open System.Diagnostics
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private options =
    {
        Model = Path.Combine(AppContext.BaseDirectory, "unused-worker-model.pmx")
        Display = (AvatarDisplay.Cell CellDisplay.Chars)
        Color = StageColor.Color
    }

let private deadlines =
    { WorkerProcess.deadlines with
        Shutdown = TimeSpan.FromSeconds 1.
    }

let private startupHang =
    { deadlines with
        Startup = TimeSpan.FromSeconds 5.
    }

let private watchdog = TimeSpan.FromSeconds 15.

let private request =
    {
        State = Scene.initial
        Columns = 60
        Rows = 13
        CellPixelWidth = 8
        CellPixelHeight = 16
        Scrims = []
        Animating = true
        MotionActive = false
        InputChangedAt = 0L
    }

let private startInfo arguments =
    let info =
        ProcessStartInfo(
            "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    // Short-lived diagnostic sockets can disappear while another fixture mounts its offline sandbox.
    info.Environment["DOTNET_EnableDiagnostics"] <- "0"
    info.ArgumentList.Add(Environment.GetCommandLineArgs().[0])
    arguments |> List.iter info.ArgumentList.Add
    info

let private launch mode marker pipe =
    startInfo [ "--avatar-test-worker"; mode; marker; pipe ]

let private fake mode marker (received: AvatarOptions) =
    if received <> options then
        invalidOp "The worker did not receive the configured model and display."

    let phase name =
        File.WriteAllText(marker + ".tmp", string Environment.ProcessId + "\n" + name)
        File.Move(marker + ".tmp", marker, true)

        if mode = name then
            Thread.Sleep Timeout.Infinite

    phase "startup"

    { new IWorkerRenderer with
        member _.Camera =
            {
                Description = "Process fixture"
                IsSoftware = true
                Face = Vector3.UnitY
                Height = 2.f
                Bounds =
                    [|
                        for x in [ -1.f; 1.f ] do
                            for y in [ 0.f; 2.f ] do
                                for z in [ -1.f; 1.f ] -> Vector3(x, y, z)
                    |]
            }

        member _.Render(_, columns, rows, _, _, _) =
            phase "render"

            if mode = "crash" then
                Environment.Exit 7

            let width = if mode = "invalid" then columns + 1 else columns
            let frame = new CellFrame(width, rows)

            for index in 0 .. width * rows - 1 do
                let offset = index * 5
                frame.Buffer[offset] <- 0x2580u
                frame.Buffer[offset + 1] <- 0xffffffu
                frame.Buffer[offset + 2] <- 0u
                frame.Buffer[offset + 3] <- 1u
                frame.Buffer[offset + 4] <- BitConverter.SingleToUInt32Bits 1.f

            RenderedViewport.Frame frame

        member _.Dispose() =
            phase "shutdown"

            if mode = "shutdown-error" then
                raise (IOException "Fixture cleanup failed.")
    }

let private renderOnce (renderer: WorkerRenderer) =
    task {
        use! _frame = renderer.Render(request, CancellationToken.None)
        return ()
    }

let tryRun arguments =
    task {
        match arguments with
        | [| "--avatar-test-worker"; mode; marker; pipe |] ->
            let! awaited1 = (WorkerProcess.run pipe (fake mode marker))
            return Some(awaited1)
        | [| "--avatar-test-parent"; marker |] ->
            let pipe =
                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

            let start name =
                pipe.TrySetResult name |> ignore
                launch "startup" marker name

            use renderer = new WorkerRenderer(options, launch = start)

            renderOnce renderer |> WorkerProcess.observe

            do! Fixtures.eventually watchdog.TotalSeconds "worker started" (fun () -> File.Exists marker)
            let! name = pipe.Task
            // The test removes the socket file that this abrupt exit leaves behind.
            Console.WriteLine("ready " + name)
            Console.ReadLine() |> ignore
            Environment.Exit 0
            return Some 0
        | _ -> return None
    }

let private workerInPhase marker phase =
    task {
        let mutable pid = None

        do!
            Fixtures.eventually watchdog.TotalSeconds "worker phase marker" (fun () ->
                if File.Exists marker then
                    match File.ReadAllLines marker with
                    | [| id; current |] when Option.forall ((=) current) phase -> pid <- Some(Int32.Parse id)
                    | _ -> ()

                pid.IsSome)

        return pid.Value
    }

let private workerPid marker = workerInPhase marker None

let private exited pid =
    try
        use child = Process.GetProcessById pid
        child.HasExited
    with :? ArgumentException ->
        true

// Called inside FSI so its load context and native import cache belong to a foreign host.
let checkExternalHost (app: string) =
    Expect.notEqual
        (Path.TrimEndingDirectorySeparator AppContext.BaseDirectory)
        (Path.GetDirectoryName app |> nonNull)
        "foreign base directory"

    Expect.isTrue (File.Exists app) "application output"
    AppContext.SetData("Galatea.App.Path", app)
    let info = WorkerProcess.startInfo "test-pipe"
    Expect.equal (Seq.toList info.ArgumentList) [ app; "--avatar-worker"; "test-pipe" ] "dotnet worker target"

    NativeLibrary.SetDllImportResolver(
        typeof<AvatarOptions>.Assembly,
        fun name _ _ ->
            if name = "galatea-avatar-gpu" then
                NativeLibrary.GetMainProgramHandle()
            else
                0n
    )

    try
        use _renderer = GpuRaster.createWithAssets [||] 0 1 "cpu"
        failtest "A library without the asset entry point created a renderer."
    with :? InvalidOperationException as error ->
        Expect.stringContains error.Message "avatar-native" "rebuild instructions"

        match error.InnerException with
        | :? EntryPointNotFoundException as missing ->
            Expect.stringContains missing.Message "avatar_gpu_create_from_assets" "asset table ABI"
        | _ -> failtestf "Expected a missing native export: %O" error

let private runFsi directory args =
    task {
        let info =
            ProcessStartInfo(
                "dotnet",
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardError = true
            )

        for arg in "fsi" :: args do
            info.ArgumentList.Add arg

        info.Environment["DOTNET_EnableDiagnostics"] <- "0"
        use child = Process.Start info |> nonNull

        try
            let diagnostic = child.StandardError.ReadToEndAsync()
            do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 30.)
            let! stderr = diagnostic
            return child.ExitCode, stderr
        finally
            if not child.HasExited then
                child.Kill(true)
    }

let tests =
    testList
        "avatar worker"
        [
            testList
                "unit"
                [
                    testCaseTask "view closes the renderer with the expired coordinator grace"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                            task {
                                let entered =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                let elapsed = Stopwatch()
                                let mutable cancelledAtClose = None

                                let renderer =
                                    { new IAvatarRenderer with
                                        member _.Description = "Controlled frame"
                                        member _.IsSoftware = true
                                        member _.ModelHeight = 2.f
                                        member _.Pan(_, _, _, _, state) = state

                                        member _.Render(request, token) =
                                            task {
                                                entered.TrySetResult() |> ignore
                                                do! Task.Delay(Timeout.Infinite, token).WaitAsync(watchdog)

                                                return
                                                    RenderedViewport.Frame(
                                                        new CellFrame(request.Columns, request.Rows)
                                                    )
                                            }

                                        member _.CloseAsync token =
                                            cancelledAtClose <- Some token.IsCancellationRequested
                                            Task.CompletedTask
                                    }

                                let view = new AvatarView(options, renderer, ignore)

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                let snapshot = ClientState.create root "main"

                                                let director =
                                                    AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)

                                                let performance = director.Publish(DirectorInput.project snapshot)

                                                view.Publish(
                                                    60,
                                                    13,
                                                    AvatarInteraction.initial,
                                                    request.State.Mode,
                                                    options.Color,
                                                    performance,
                                                    TerminalTheme.avatarPalette,
                                                    false
                                                )

                                                view.Start()
                                                do! entered.Task.WaitAsync watchdog
                                            })
                                        (fun () ->
                                            task {
                                                elapsed.Start()
                                                do! view.CloseAsync()
                                                elapsed.Stop()
                                            })

                                Expect.isLessThan
                                    elapsed.Elapsed
                                    (WorkerProcess.deadlines.Shutdown * 1.5)
                                    "disposal spends a single grace period"

                                Expect.equal cancelledAtClose (Some true) "Close shares the coordinator deadline"
                            })

                    testCase "camera cursor rejects every truncated prefix and trailing data" (fun () ->
                        let camera: WorkerCamera =
                            {
                                Description = "fixture"
                                IsSoftware = false
                                Face = Vector3.One
                                Height = 2.f
                                Bounds = Array.create 8 Vector3.Zero
                            }

                        let bytes = WorkerProtocol.encodeCamera camera
                        Expect.equal (WorkerProtocol.decodeCamera bytes) camera "sequential fields round trip"

                        for length in 0 .. bytes.Length - 1 do
                            Expect.throwsT<EndOfStreamException>
                                (fun () -> WorkerProtocol.decodeCamera bytes[.. length - 1] |> ignore)
                                "each field is bounded by the remaining bytes"

                        Expect.throwsT<InvalidDataException>
                            (fun () -> WorkerProtocol.decodeCamera (Array.append bytes [| 0uy |]) |> ignore)
                            "camera bodies have no trailing fields")
                    testCase "cell response framing rejects every control message kind" (fun () ->
                        use frame = new CellFrame(1, 1)
                        frame.Buffer.AsSpan(0, 5).Clear()
                        frame.Buffer[0] <- 0x20u
                        use decoded = AvatarTests.roundTripFrame frame
                        let bytes = Array.zeroCreate<byte>(WorkerProtocol.dimensions 1 1)
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(), 0x20u)

                        Expect.sequenceEqual
                            (decoded.Words.ToArray())
                            (frame.Words.ToArray())
                            "cell kind preserves words"

                        for kind in
                            [
                                WorkerProtocol.initialize
                                WorkerProtocol.camera
                                WorkerProtocol.error
                                WorkerProtocol.render
                                WorkerProtocol.stop
                                255uy
                            ] do
                            Expect.throwsT<InvalidDataException>
                                (fun () ->
                                    use _decoded = WorkerProtocol.decodeFrameWithKind kind 1 1 (ReadOnlyMemory bytes) in
                                    ())
                                "a control message cannot be interpreted as a frame")
                    testCase "an unavailable viewport crosses the worker wire without cells"
                    <| fun () ->
                        use decoded = AvatarTests.roundTripViewport 480 135 RenderedViewport.Unavailable

                        Expect.equal
                            decoded
                            RenderedViewport.Unavailable
                            "the result reports a temporary viewport refusal"

                    testCase "active and calm pacing respect renderer and user caps"
                    <| fun () ->
                        for mode in CellDisplay.Ordered do
                            let mode = AvatarRenderMode.Cell mode
                            Expect.equal (FramePacing.target mode true true 60.) 24. "software cell cap"
                            Expect.equal (FramePacing.target mode false true 120.) 60. "hardware cell cap"
                            Expect.equal (FramePacing.target mode true false 60.) 15. "calm software cells"
                            Expect.equal (FramePacing.target mode false false 60.) 15. "calm hardware cells"

                        for mode, cap in [ AvatarRenderMode.Graphics, 30.; AvatarRenderMode.Sixel, 24. ] do
                            Expect.equal (FramePacing.target mode false true 60.) cap "active graphics cap"
                            Expect.equal (FramePacing.target mode false false 60.) 15. "calm graphics cap"
                            Expect.equal (FramePacing.target mode false false 10.) 10. "lower target remains effective"
                            Expect.equal (FramePacing.target mode false true 0.) 0. "zero stays uncapped"

                    testCase "scene messages round trip and reject excess or nonfinite data"
                    <| fun () ->
                        let value =
                            { request with
                                CellPixelWidth = 10
                                CellPixelHeight = 20
                                Scrims =
                                    [
                                        {
                                            Column = 2
                                            Row = 1
                                            Columns = 6
                                            Rows = 1
                                            Tint = struct (10uy, 15uy, 21uy)
                                            Amount = 0.76
                                        }
                                    ]
                                State =
                                    { Scene.initial with
                                        Action = Galatea.Avatar.Action.Dance
                                        Presence = AvatarPresence.Sleeping
                                        PresenceStart = -10.
                                        PresenceFrom = 0.4f
                                        Expression = Expression.Shy
                                        Gaze = Vector2(0.2f, 0.5f)
                                        Mode = AvatarRenderMode.Sixel
                                    }
                            }

                        let bytes = WorkerProtocol.encodeRequest value
                        let state, columns, rows, cw, ch, scrims = WorkerProtocol.decodeRequest bytes

                        Expect.equal
                            (state, columns, rows, cw, ch)
                            (value.State, value.Columns, value.Rows, 10, 20)
                            "complete scene and cell pixel dimensions"

                        Expect.equal scrims value.Scrims "clipped scrims reach the raster encoder"

                        let invalidScrim =
                            { value.Scrims.Head with
                                Columns = value.Columns
                            }

                        Expect.throwsT<InvalidDataException>
                            (fun () -> WorkerProtocol.encodeRequest { value with Scrims = [ invalidScrim ] } |> ignore)
                            "scrims must fit the request grid"

                        Expect.throwsT<InvalidDataException>
                            (fun () -> WorkerProtocol.decodeRequest (Array.append bytes [| 0uy |]) |> ignore)
                            "trailing data"

                        Expect.throwsT<InvalidDataException>
                            (fun () -> WorkerProtocol.encodeRequest { value with Columns = Int32.MaxValue } |> ignore)
                            "grid admission"

                        let invalid =
                            WorkerProtocol.encodeRequest
                                { value with
                                    State = { value.State with Time = Double.NaN }
                                }

                        Expect.throwsT<InvalidDataException>
                            (fun () -> WorkerProtocol.decodeRequest invalid |> ignore)
                            "nonfinite time"
                    testCase "raster scrims use the cell bounds at the encoded pixel size"
                    <| fun () ->
                        let samples = Array.create (6 * 4 * 2) 0xFF5A82D2u

                        let scrim =
                            {
                                Column = 1
                                Row = 1
                                Columns = 1
                                Rows = 1
                                Tint = struct (10uy, 30uy, 50uy)
                                Amount = 0.5
                            }

                        WorkerProcess.tintGraphics 3 2 [ scrim ] 6 4 samples

                        for y in 0..3 do
                            for x in 0..5 do
                                let i = (y * 6 + x) * 2

                                let expected =
                                    if x >= 2 && x < 4 && y >= 2 then
                                        0xFF46506Eu
                                    else
                                        0xFF5A82D2u

                                Expect.equal samples[i] expected "only covered color is blended"
                                Expect.equal samples[i + 1] 0xFF5A82D2u "picking data is preserved"
                    testCase "overlapping graphics scrims tint each pixel once at the strongest amount"
                    <| fun () ->
                        let samples = Array.create (5 * 2) 0xFFC8C8C8u

                        let scrim =
                            {
                                Column = 0
                                Row = 0
                                Columns = 4
                                Rows = 1
                                Tint = struct (0uy, 0uy, 0uy)
                                Amount = 0.6
                            }

                        WorkerProcess.tintGraphics
                            5
                            1
                            [
                                scrim
                                { scrim with Column = 1; Columns = 2 }
                                { scrim with
                                    Column = 3
                                    Columns = 2
                                    Amount = 0.8
                                }
                            ]
                            5
                            1
                            samples

                        Expect.sequenceEqual
                            [ for x in 0..4 -> samples[x * 2] ]
                            [ 0xFF505050u; 0xFF505050u; 0xFF505050u; 0xFF282828u; 0xFF282828u ]
                            "equal and stronger overlap both blend from the source"

                    testCase "graphics reuse keys on post-scrim RGB and gives each frame its own payload"
                    <| fun () ->
                        let graphics = WorkerProcess.GraphicsEncoder()
                        let mutable encodes = 0

                        let encode _ _ (samples: uint32 array) =
                            encodes <- encodes + 1
                            let payload = ArrayPool<byte>.Shared.Rent 1
                            payload[0] <- byte samples[0]
                            ValueSome(struct (payload, 1))

                        let scrim amount =
                            {
                                Column = 0
                                Row = 0
                                Columns = 1
                                Rows = 1
                                Tint = struct (65uy, 66uy, 67uy)
                                Amount = amount
                            }

                        let frame format width height word pick scrims =
                            let samples =
                                Array.init (width * height * 2) (fun i -> if i % 2 = 0 then word else pick)

                            let struct (bytes, length) =
                                graphics.Encode 1 1 1 scrims format encode width height samples
                                |> ValueOption.get

                            let result = new CellFrame(1, 1, graphicsFormat = format)
                            result.SetGraphicsUtf8(bytes, length)
                            result.Buffer[3] <- samples[1]
                            result

                        let kitty, sixel = GraphicsFormat.KittyPng, GraphicsFormat.SixelDcs
                        use first = frame kitty 2 1 0xFF000000u 12u [ scrim 1. ]
                        use same = frame kitty 2 1 0x18010203u 37u [ scrim 1. ]
                        Expect.equal encodes 1 "identical post-scrim RGB reuses the encoding despite different sources"
                        Expect.equal same.Words[3] 37u "the latest picking data is retained"

                        let buffer (value: CellFrame) =
                            match value.TryGetGraphicsUtf8() with
                            | ValueSome(struct (bytes, _)) -> bytes
                            | ValueNone -> failtest "expected a graphics payload"

                        Expect.isFalse
                            (obj.ReferenceEquals(buffer first, buffer same))
                            "each frame owns a separate rent"

                        (first :> IDisposable).Dispose()
                        use changed = frame kitty 2 1 0xFF000043u 13u [ scrim 0. ]

                        Expect.equal
                            (AvatarTests.graphicsText changed)
                            (Some "C")
                            "new scrims update reused lookup tables"

                        Expect.equal
                            (AvatarTests.graphicsText same)
                            (Some "A")
                            "disposing the first frame leaves its successor intact"

                        Expect.equal encodes 2 "changed RGB encodes again"

                        (same :> IDisposable).Dispose()
                        use reused = frame kitty 2 1 0x00000043u 0u []

                        Expect.equal
                            (AvatarTests.graphicsText reused)
                            (Some "C")
                            "post-scrim cache outlives every owning frame"

                        Expect.equal encodes 2 "different scrim lists can produce identical RGB"

                        let samples = [| 67u; 0u; 67u; 0u |]
                        let refused = graphics.Encode 0 1 1 [] kitty encode 2 1 samples
                        Expect.isTrue refused.IsNone "the same RGB cannot reuse a payload with a tighter budget"
                        Expect.equal encodes 3 "the over-budget encoder result does not become a cache entry"

                        use resized = frame kitty 1 2 0x00000043u 0u []
                        Expect.equal encodes 4 "equal pixel counts with different dimensions miss the cache"
                        use switched = frame sixel 1 2 0x00000043u 0u []
                        Expect.equal encodes 5 "changing formats misses the cache"
                        use sixelAgain = frame sixel 1 2 0x00000043u 0u []

                        Expect.equal
                            (AvatarTests.graphicsText sixelAgain)
                            (AvatarTests.graphicsText switched)
                            "Sixel also reuses the payload"

                        Expect.equal encodes 5 "identical Sixel body is encoded once"

                        let samples = [| 0x00000043u; 0u; 0x00000044u; 0u |]
                        let reuse = graphics.Encode 1 1 1 [ scrim 0. ] sixel encode 1 2

                        let render () =
                            let struct (bytes, _) = reuse samples |> ValueOption.get
                            ArrayPool<byte>.Shared.Return bytes

                        render ()
                        Expect.equal encodes 6 "a difference in the last pixel misses the cache"

                        let before = GC.GetAllocatedBytesForCurrentThread()

                        for _ = 1 to 32 do
                            render ()

                        let allocated = GC.GetAllocatedBytesForCurrentThread() - before

                        Expect.isLessThan
                            allocated
                            (32L * 512L)
                            "the warmed cache allocates less than one table per frame"

                    testCase "presence decoding rejects invalid choices and transition parameters"
                    <| fun () ->
                        let rejects value =
                            Expect.throwsT<InvalidDataException>
                                (fun () -> WorkerProtocol.decodeRequest value |> ignore)
                                "invalid presence rejected at the worker boundary"

                        for start, weight in
                            [
                                Double.NaN, 0.f
                                Double.PositiveInfinity, 0.f
                                0., Single.NaN
                                0., Single.NegativeInfinity
                                0., -0.01f
                                0., 1.01f
                            ] do
                            WorkerProtocol.encodeRequest
                                { request with
                                    State =
                                        { Scene.initial with
                                            PresenceStart = start
                                            PresenceFrom = weight
                                        }
                                }
                            |> rejects

                        let invalid = WorkerProtocol.encodeRequest request
                        BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(82, 4), 2)
                        rejects invalid
                    testCase "packed frames require a visible single-column glyph in every cell"
                    <| fun () ->
                        let bytes = Array.zeroCreate<byte>(WorkerProtocol.dimensions 2 1)
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x1d11eu)
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), 0x28ffu)

                        let decode () =
                            WorkerProtocol.decodeFrameWithKind WorkerProtocol.frame 2 1 (ReadOnlyMemory bytes)
                            |> AvatarTests.frameCells

                        use valid = decode ()
                        Expect.equal valid.Words[0] 0x1d11eu "supplementary scalar preserved"
                        Expect.equal valid.Words[5] 0x28ffu "Braille scalar preserved"

                        for scalar in [ 0x1bu; 0x301u; 0xd800u; 0x1f600u; 0x110000u; UInt32.MaxValue ] do
                            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), scalar)

                            Expect.throwsT<InvalidDataException>
                                (fun () -> use _frame = decode () in ())
                                "invalid glyph in the second cell is rejected"
                    testCase "graphics frames reject invalid PNG signatures and unsafe terminal framing"
                    <| fun () ->
                        let rejects kind (payload: byte array) =
                            let cellBytes = WorkerProtocol.dimensions 1 1
                            let body = Array.zeroCreate<byte>(cellBytes + 4 + payload.Length)
                            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), uint32 ' ')
                            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(cellBytes, 4), payload.Length)
                            payload.CopyTo(body, cellBytes + 4)

                            Expect.throwsT<InvalidDataException>
                                (fun () ->
                                    use _frame = WorkerProtocol.decodeFrameWithKind kind 1 1 (ReadOnlyMemory body) in
                                    ())
                                "the malformed payload is rejected during decoding"

                        rejects WorkerProtocol.graphicsFrame "bm90IGEgcG5n"B
                        rejects WorkerProtocol.graphicsFrame "iVBORw0KGgo"B
                        rejects WorkerProtocol.graphicsFrame "iVBORw0KGgoA\u001b\\AA"B
                        rejects WorkerProtocol.sixelFrame "\u001bP0;1;0q\"\u001b\\"B

                        for control in [ 0x1buy; 0x9buy; 0x9cuy ] do
                            let payload = "\u001bP0;1;0q\"1;1;1;1?\u001b\\"B |> Array.copy
                            payload[payload.Length - 3] <- control
                            rejects WorkerProtocol.sixelFrame payload

                    testCaseTask "message length is checked before body allocation"
                    <| fun () ->
                        task {
                            use stream =
                                new MemoryStream([| WorkerProtocol.frame; 255uy; 255uy; 255uy; 127uy |])

                            do!

                                Galatea.TestSupport.throwsTask<InvalidDataException>

                                    (fun () ->
                                        task {
                                            let! _ =
                                                WorkerProtocol.read stream 80 CancellationToken.None (fun _ _ -> ())

                                            return ()
                                        })

                                    "oversized body"
                        }
                ]
            testList
                "integration"
                [
                    testCaseTask "FSI loads the client outside its base and reports an incompatible native library"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                            task {
                                let script = Path.Combine(root, "host.fsx")

                                File.WriteAllText(
                                    script,
                                    "#r \"Galatea.App.Tests.dll\"\nGalatea.App.AvatarWorkerTests.checkExternalHost fsi.CommandLineArgs[1]"
                                )

                                let! code, diagnostic =
                                    runFsi
                                        root
                                        [
                                            "-I:" + AppContext.BaseDirectory
                                            script
                                            Path.Combine(AppContext.BaseDirectory, "Galatea.App.dll")
                                        ]

                                Expect.equal code 0 diagnostic
                            })

                    testCaseTask "capture resolves equivalent FSI library directories before creating output"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                            task {
                                let script =
                                    Path.GetFullPath(
                                        Path.Combine(__SOURCE_DIRECTORY__, "../../tools/Avatar/capture.fsx")
                                    )

                                let output = Path.Combine(root, "output")
                                let model = Path.Combine(root, "missing.pmx")
                                let args = [ script; "--"; "--model"; model; "--output"; output ]
                                let refs = AppContext.BaseDirectory

                                let! code, diagnostic =
                                    runFsi
                                        root
                                        ([ "-I"; refs; "--lib:" + Path.Combine(refs, "."); "/I:" + refs ] @ args)

                                Expect.notEqual code 0 "missing model"
                                Expect.stringContains diagnostic "FileNotFoundException" diagnostic
                                Expect.stringContains diagnostic model "normalized to one binary directory"
                                Expect.isFalse (Directory.Exists output) "no output created"

                                File.Copy(
                                    Path.Combine(refs, "Galatea.Client.dll"),
                                    Path.Combine(root, "Galatea.Client.dll")
                                )

                                let! code, diagnostic = runFsi root ([ "-I:" + refs; "/I"; root ] @ args)
                                Expect.notEqual code 0 "ambiguous binary directories"
                                Expect.stringContains diagnostic "Pass one Galatea.Client output directory" diagnostic
                                Expect.isFalse (Directory.Exists output) "ambiguous input created no output"
                            })

                    testCaseTask "creation is lazy and successful frames preserve metadata and ownership"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                    task {
                                        let marker = Path.Combine(root, "worker")

                                        use renderer =
                                            new WorkerRenderer(
                                                options,
                                                launch = launch "normal" marker,
                                                deadlines = deadlines
                                            )

                                        Expect.isFalse (File.Exists marker) "construction starts no child"
                                        use! frame = renderer.Render(request, CancellationToken.None)
                                        let! pid = workerPid marker

                                        Expect.equal
                                            (AvatarTests.frameCells frame).Buffer[0]
                                            0x2580u
                                            "packed cell copied"

                                        Expect.equal renderer.Description "Process fixture" "child metadata"

                                        Expect.isTrue
                                            renderer.IsSoftware
                                            "software adapter survives the worker handshake"

                                        Expect.notEqual
                                            (renderer.Pan(60, 13, 1, 0, Scene.initial)).Pan
                                            Vector3.Zero
                                            "camera metadata is usable"

                                        do! renderer.CloseAsync()

                                        do!
                                            Fixtures.eventually watchdog.TotalSeconds "graceful worker exit" (fun () ->
                                                exited pid)

                                        return
                                            Expect.equal
                                                (AvatarTests.frameCells frame).Buffer[0]
                                                0x2580u
                                                "selected frame outlives the worker"
                                    })

                        }
                    testCaseTask "disposing during launch prevents the worker from starting"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                            task {
                                let marker = Path.Combine(root, "worker")

                                let started =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                let continueLaunch =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                use renderer =
                                    new WorkerRenderer(
                                        options,
                                        launch =
                                            (fun pipe ->
                                                started.TrySetResult() |> ignore

                                                continueLaunch.Task
                                                    .WaitAsync(TimeSpan.FromSeconds 5.)
                                                    .GetAwaiter()
                                                    .GetResult()

                                                launch "normal" marker pipe),
                                        deadlines = deadlines
                                    )

                                let running = Task.Run(Func<Task>(fun () -> renderOnce renderer))

                                try
                                    do! started.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                    do! renderer.CloseAsync()
                                finally
                                    continueLaunch.TrySetResult() |> ignore

                                do!
                                    Galatea.TestSupport.throwsTask<ObjectDisposedException>
                                        (fun () -> task { do! running.WaitAsync(TimeSpan.FromSeconds 3.) })
                                        "disposal wins startup"

                                Expect.isFalse (File.Exists marker) "no child starts after disposal"
                            })

                    testCaseTask "startup and render hangs time out and release the worker"
                    <| fun () ->
                        task {
                            for mode in [ "startup"; "render" ] do
                                do!
                                    Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                        task {
                                            let marker = Path.Combine(root, "worker")

                                            use renderer =
                                                new WorkerRenderer(
                                                    options,
                                                    launch = launch mode marker,
                                                    deadlines =
                                                        if mode = "startup" then
                                                            startupHang
                                                        else
                                                            { deadlines with
                                                                Frame = TimeSpan.FromSeconds 1.
                                                            }
                                                )

                                            use limit = new CancellationTokenSource(watchdog)
                                            let running = renderOnce renderer
                                            let! pid = workerInPhase marker (Some mode)

                                            do!
                                                Galatea.TestSupport.throwsTask<TimeoutException>
                                                    (fun () -> task { do! running.WaitAsync(limit.Token) })
                                                    mode

                                            do! renderer.CloseAsync()

                                            return!
                                                Fixtures.eventually
                                                    watchdog.TotalSeconds
                                                    "timed-out worker exit"
                                                    (fun () -> exited pid)
                                        })

                        }
                    testCaseTask "cancellation interrupts initialization and rendering"
                    <| fun () ->
                        task {
                            for mode in [ "startup"; "render" ] do
                                do!
                                    Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                        task {
                                            let marker = Path.Combine(root, "worker")
                                            use renderer = new WorkerRenderer(options, launch = launch mode marker)
                                            use cancellation = new CancellationTokenSource()
                                            let running = renderer.Render(request, cancellation.Token)

                                            let! pid = workerInPhase marker (Some mode)
                                            cancellation.Cancel()

                                            do!
                                                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                                    (fun () ->
                                                        task {
                                                            let! awaited3 = running.WaitAsync(TimeSpan.FromSeconds 3.)
                                                            use _frame = awaited3
                                                            return ()
                                                        })
                                                    "cancellation")

                                            do! renderer.CloseAsync()

                                            return!
                                                Fixtures.eventually
                                                    watchdog.TotalSeconds
                                                    "cancelled worker exit"
                                                    (fun () -> exited pid)
                                        })

                        }
                    testCaseTask "cancelling a stuck worker shutdown kills and reaps the rendering process"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                            task {
                                let marker = Path.Combine(root, "worker")
                                use renderer = new WorkerRenderer(options, launch = launch "shutdown" marker)
                                use! _frame = renderer.Render(request, CancellationToken.None).WaitAsync(watchdog)
                                let! pid = workerInPhase marker (Some "render")
                                use grace = new CancellationTokenSource()
                                let closing = (renderer :> IAvatarRenderer).CloseAsync grace.Token
                                let joining = renderer.CloseAsync()

                                Expect.isTrue
                                    (obj.ReferenceEquals(closing, joining))
                                    "repeated close joins the same task"

                                try
                                    let! stopping = workerInPhase marker (Some "shutdown")
                                    Expect.equal stopping pid "the rendering worker entered shutdown"
                                    Expect.isFalse closing.IsCompleted "shutdown awaits cancellation"
                                finally
                                    grace.Cancel()

                                do! Task.WhenAll(closing, joining).WaitAsync watchdog
                                Expect.isTrue (exited pid) "Close waited for the worker to exit"

                                if OperatingSystem.IsLinux() then
                                    Expect.isFalse (Directory.Exists $"/proc/{pid}") "Close reaped the PID"
                            })

                    testCaseTask "failed GPU destruction is reported after worker exit"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                    task {
                                        let marker = Path.Combine(root, "worker")

                                        let renderer =
                                            new WorkerRenderer(
                                                options,
                                                launch = launch "shutdown-error" marker,
                                                deadlines = deadlines
                                            )

                                        use! _frame = renderer.Render(request, CancellationToken.None)
                                        let! pid = workerPid marker

                                        do!
                                            Galatea.TestSupport.throwsTask<IOException>
                                                (fun () -> task { do! renderer.CloseAsync() })
                                                "failed child cleanup must not be treated as success"

                                        do!
                                            Galatea.TestSupport.throwsTask<IOException>
                                                (fun () -> task { do! renderer.CloseAsync() })
                                                "subsequent close observes the same failure"

                                        return!
                                            Fixtures.eventually
                                                watchdog.TotalSeconds
                                                "failed cleanup worker exit"
                                                (fun () -> exited pid)
                                    })

                        }
                    testCaseTask "crashes and mismatched frame dimensions fail before presentation"
                    <| fun () ->
                        task {
                            for mode in [ "crash"; "invalid" ] do
                                do!
                                    Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                        task {
                                            let marker = Path.Combine(root, "worker")

                                            use renderer =
                                                new WorkerRenderer(
                                                    options,
                                                    launch = launch mode marker,
                                                    deadlines = deadlines
                                                )

                                            do!
                                                Galatea.TestSupport.throwsTask<exn>
                                                    (fun () -> renderOnce renderer)
                                                    mode

                                            let! pid = workerPid marker
                                            do! renderer.CloseAsync()

                                            return!
                                                Fixtures.eventually
                                                    watchdog.TotalSeconds
                                                    "failed worker exit"
                                                    (fun () -> exited pid)
                                        })

                        }
                    testCaseTask "worker exits after abrupt parent loss during GPU initialization"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                    task {
                                        let marker = Path.Combine(root, "worker")

                                        use parent =
                                            new Process(StartInfo = startInfo [ "--avatar-test-parent"; marker ])

                                        let pipe = ref None
                                        Expect.isTrue (parent.Start()) "parent starts"

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! ready =
                                                            parent.StandardOutput
                                                                .ReadLineAsync()
                                                                .WaitAsync(TimeSpan.FromSeconds 5.)

                                                        match ready with
                                                        | null ->
                                                            failtest
                                                                "The parent closed its output before reporting its worker."
                                                        | line ->
                                                            Expect.isTrue
                                                                (line.StartsWith("ready ", StringComparison.Ordinal))
                                                                "parent holds a live worker"

                                                            pipe.Value <- Some(line.Substring "ready ".Length)

                                                        let! pid = workerPid marker
                                                        parent.StandardInput.WriteLine "exit"
                                                        parent.StandardInput.Flush()

                                                        do!
                                                            parent
                                                                .WaitForExitAsync()
                                                                .WaitAsync(TimeSpan.FromSeconds 5.)


                                                        return!
                                                            Fixtures.eventually
                                                                watchdog.TotalSeconds
                                                                "orphan worker exit"
                                                                (fun () -> exited pid)

                                                    })
                                                (fun () ->
                                                    task {
                                                        if not parent.HasExited then
                                                            parent.StandardInput.Close()

                                                            do!
                                                                parent
                                                                    .WaitForExitAsync()
                                                                    .WaitAsync(TimeSpan.FromSeconds 5.)

                                                        // Environment.Exit skipped the renderer disposal that deletes its socket file.
                                                        pipe.Value
                                                        |> Option.iter (fun name ->
                                                            File.Delete(
                                                                if Path.IsPathRooted name then
                                                                    name
                                                                else
                                                                    Path.Combine(
                                                                        Path.GetTempPath(),
                                                                        "CoreFxPipe_" + name
                                                                    )
                                                            ))
                                                    }))
                                    })

                        }
                    testCaseTask "a stuck initializer leaves conversation input and shutdown responsive"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-worker-" (fun root ->
                                    task {
                                        let marker = Path.Combine(root, "worker")
                                        let path = Path.Combine(root, "tui.json")

                                        ClientPresentationFixture.writePreferences
                                            path
                                            { ClientPreferences.defaults with
                                                avatar = Some options
                                            }
                                        |> Result.defaultWith failtest

                                        let device = TestTerminalDevice(100, 45)
                                        use peer = new ClientConnectionFixture()
                                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                                        let factory config invalidate =
                                            let renderer =
                                                new WorkerRenderer(
                                                    config,
                                                    launch = launch "startup" marker,
                                                    deadlines = startupHang
                                                )

                                            new AvatarView(config, renderer, invalidate)

                                        let running =
                                            TestTerminalClient.runWithAvatar
                                                factory
                                                device
                                                (ignore, ignore)
                                                (fun _ -> Ok())
                                                (Some path)
                                                root
                                                "main"
                                                peer.Connection
                                                cancellation.Token

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            Fixtures.eventually
                                                                watchdog.TotalSeconds
                                                                "conversation available"
                                                                (fun () -> device.Contains "❯ ")

                                                        let! _ = workerInPhase marker (Some "startup")
                                                        device.Push "retained draft"

                                                        do!
                                                            Fixtures.eventually
                                                                watchdog.TotalSeconds
                                                                "input during GPU initialization"
                                                                (fun () -> device.Contains "retained draft")


                                                        do!
                                                            Fixtures.eventually
                                                                watchdog.TotalSeconds
                                                                "avatar timeout notice"
                                                                (fun () -> device.Contains "Avatar disabled")


                                                        do!
                                                            peer.Notify(
                                                                ServerFrame.Event(
                                                                    HostEvent.Delta(
                                                                        "main",
                                                                        Some "after-worker",
                                                                        false,
                                                                        "Conversation still works"
                                                                    )
                                                                ),
                                                                cancellation.Token
                                                            )


                                                        return!
                                                            Fixtures.eventually
                                                                watchdog.TotalSeconds
                                                                "stream after timeout"
                                                                (fun () -> device.Contains "Conversation still works")

                                                    })
                                                (fun () ->
                                                    task {
                                                        cancellation.Cancel()
                                                        return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                                    }))

                                        let! pid = workerPid marker

                                        return!
                                            Fixtures.eventually watchdog.TotalSeconds "UI worker exit" (fun () ->
                                                exited pid)
                                    })

                        }
                ]
        ]
