module Galatea.App.AvatarWorkerTests

open System
open System.Buffers.Binary
open System.Diagnostics
open System.IO
open System.Numerics
open System.Reflection
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private options =
    { Model = Path.Combine(Path.GetTempPath(), "unused-worker-model.pmx")
      Display = AvatarDisplay.Chars }

let private deadlines =
    { WorkerProcess.deadlines with
        Shutdown = TimeSpan.FromSeconds 1. }

let private startupHang =
    { deadlines with
        Startup = TimeSpan.FromSeconds 5. }

let private watchdog = TimeSpan.FromSeconds 15.

let private request =
    { State = Scene.initial
      Columns = 60
      Rows = 13
      CellPixelWidth = 8
      CellPixelHeight = 16
      Scrims = []
      Animating = true
      InputChangedAt = 0L }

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
    info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location)
    arguments |> List.iter info.ArgumentList.Add
    info

let private launch mode marker pipe =
    startInfo [ "--avatar-test-worker"; mode; marker; pipe ]

let private waitFor label condition =
    task {
        let elapsed = Stopwatch.StartNew()

        while not (condition ()) do
            if elapsed.Elapsed > watchdog then
                failtest ("Timeout: " + label)

            do! System.Threading.Tasks.Task.Delay(10)

        return ()
    }

let private temporary action =
    task {
        let root = TestPaths.temporaryPath "galatea-avatar-worker-"
        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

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
            { Description = "Process fixture"
              Face = Vector3.UnitY
              Height = 2.f
              Bounds =
                [| for x in [ -1.f; 1.f ] do
                       for y in [ 0.f; 2.f ] do
                           for z in [ -1.f; 1.f ] -> Vector3(x, y, z) |] }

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

            frame

        member _.Dispose() =
            phase "shutdown"

            if mode = "shutdown-error" then
                raise (IOException "Fixture cleanup failed.") }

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
            use renderer = new WorkerRenderer(options, launch = launch "startup" marker)

            renderOnce renderer |> WorkerProcess.observe

            do! waitFor "worker started" (fun () -> File.Exists marker)
            Console.WriteLine "ready"
            Console.ReadLine() |> ignore
            Environment.Exit 0
            return Some 0
        | _ -> return None
    }

let private workerInPhase marker phase =
    task {
        let mutable pid = None

        do!
            waitFor "worker phase marker" (fun () ->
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

let private adapter (renderer: WorkerRenderer) =
    { new IAvatarRenderer with
        member _.Description = renderer.Description
        member _.ModelHeight = renderer.ModelHeight
        member _.Render(request, token) = renderer.Render(request, token)

        member _.Pan(width, height, dx, dy, state) =
            renderer.Pan(width, height, dx, dy, state)

        member _.Dispose() = (renderer :> IDisposable).Dispose() }

let tests =
    testList
        "avatar worker"
        [ testList
              "unit"
              [ testCase "scene messages round trip and reject excess or nonfinite data"
                <| fun () ->
                    let value =
                        { request with
                            CellPixelWidth = 10
                            CellPixelHeight = 20
                            Scrims =
                                [ { Column = 2
                                    Row = 1
                                    Columns = 6
                                    Rows = 1
                                    Tint = struct (10uy, 15uy, 21uy)
                                    Amount = 0.76 } ]
                            State =
                                { Scene.initial with
                                    Action = Galatea.Avatar.Action.Dance
                                    Presence = AvatarPresence.Sleeping
                                    PresenceStart = -10.
                                    PresenceFrom = 0.4f
                                    Expression = Expression.Shy
                                    Gaze = Vector2(0.2f, 0.5f)
                                    Mode = AvatarRenderMode.Sixel } }

                    let bytes = WorkerProtocol.encodeRequest value
                    let state, columns, rows, cw, ch, scrims = WorkerProtocol.decodeRequest bytes

                    Expect.equal
                        (state, columns, rows, cw, ch)
                        (value.State, value.Columns, value.Rows, 10, 20)
                        "complete scene and cell pixel dimensions"

                    Expect.equal scrims value.Scrims "clipped scrims reach the raster encoder"

                    let invalidScrim =
                        { value.Scrims.Head with
                            Columns = value.Columns }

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
                                State = { value.State with Time = Double.NaN } }

                    Expect.throwsT<InvalidDataException>
                        (fun () -> WorkerProtocol.decodeRequest invalid |> ignore)
                        "nonfinite time"
                testCase "raster scrims use the cell bounds at the encoded pixel size"
                <| fun () ->
                    let samples = Array.create (6 * 4 * 2) 0xFF5A82D2u

                    let scrim =
                        { Column = 1
                          Row = 1
                          Columns = 1
                          Rows = 1
                          Tint = struct (10uy, 30uy, 50uy)
                          Amount = 0.5 }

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
                testCase "presence decoding rejects invalid choices and transition parameters"
                <| fun () ->
                    let rejects value =
                        Expect.throwsT<InvalidDataException>
                            (fun () -> WorkerProtocol.decodeRequest value |> ignore)
                            "invalid presence rejected at the worker boundary"

                    for start, weight in
                        [ Double.NaN, 0.f
                          Double.PositiveInfinity, 0.f
                          0., Single.NaN
                          0., Single.NegativeInfinity
                          0., -0.01f
                          0., 1.01f ] do
                        WorkerProtocol.encodeRequest
                            { request with
                                State =
                                    { Scene.initial with
                                        PresenceStart = start
                                        PresenceFrom = weight } }
                        |> rejects

                    let invalid = WorkerProtocol.encodeRequest request
                    BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(82, 4), 2)
                    rejects invalid
                testCase "packed frames require a visible single-column glyph in every cell"
                <| fun () ->
                    let bytes = Array.zeroCreate<byte> (WorkerProtocol.dimensions 2 1)
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x1d11eu)
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), 0x28ffu)
                    use valid = WorkerProtocol.decodeFrame 2 1 bytes
                    Expect.equal valid.Words[0] 0x1d11eu "supplementary scalar preserved"
                    Expect.equal valid.Words[5] 0x28ffu "Braille scalar preserved"

                    for scalar in [ 0x1bu; 0x301u; 0xd800u; 0x1f600u; 0x110000u; UInt32.MaxValue ] do
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), scalar)

                        Expect.throwsT<InvalidDataException>
                            (fun () -> use _frame = WorkerProtocol.decodeFrame 2 1 bytes in ())
                            "invalid glyph in the second cell is rejected"
                testCase "graphics frames reject invalid PNG signatures and unsafe terminal framing"
                <| fun () ->
                    let rejects kind (payload: byte array) =
                        let cellBytes = WorkerProtocol.dimensions 1 1
                        let body = Array.zeroCreate<byte> (cellBytes + 4 + payload.Length)
                        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), uint32 ' ')
                        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(cellBytes, 4), payload.Length)
                        payload.CopyTo(body, cellBytes + 4)

                        Expect.throwsT<InvalidDataException>
                            (fun () ->
                                use _frame = WorkerProtocol.decodeFrameWithKind kind 1 1 (ReadOnlyMemory body) in ())
                            "the malformed payload is rejected during decoding"

                    rejects WorkerProtocol.graphicsFrame "bm90IGEgcG5n"B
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
                                        let! _ = WorkerProtocol.read stream 80 CancellationToken.None (fun _ _ -> ())
                                        return ()
                                    })

                                "oversized body"
                    } ]
          testList
              "integration"
              [ testCaseTask "creation is lazy and successful frames preserve metadata and ownership"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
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
                                    Expect.equal frame.Buffer[0] 0x2580u "packed cell copied"
                                    Expect.equal renderer.Description "Process fixture" "child metadata"

                                    Expect.notEqual
                                        (renderer.Pan(60, 13, 1, 0, Scene.initial)).Pan
                                        Vector3.Zero
                                        "camera metadata is usable"

                                    (renderer :> IDisposable).Dispose()
                                    do! waitFor "graceful worker exit" (fun () -> exited pid)
                                    return Expect.equal frame.Buffer[0] 0x2580u "selected frame outlives the worker"
                                })

                    }
                testCaseTask "disposing during launch prevents the worker from starting"
                <| fun () ->
                    temporary (fun root ->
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
                                (renderer :> IDisposable).Dispose()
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
                                temporary (fun root ->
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
                                                            Frame = TimeSpan.FromSeconds 1. }
                                            )

                                        use limit = new CancellationTokenSource(watchdog)
                                        let running = renderOnce renderer
                                        let! pid = workerInPhase marker (Some mode)

                                        do!
                                            Galatea.TestSupport.throwsTask<TimeoutException>
                                                (fun () -> task { do! running.WaitAsync(limit.Token) })
                                                mode

                                        (renderer :> IDisposable).Dispose()
                                        return! waitFor "timed-out worker exit" (fun () -> exited pid)
                                    })

                    }
                testCaseTask "cancellation interrupts initialization and rendering"
                <| fun () ->
                    task {
                        for mode in [ "startup"; "render" ] do
                            do!
                                temporary (fun root ->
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

                                        (renderer :> IDisposable).Dispose()
                                        return! waitFor "cancelled worker exit" (fun () -> exited pid)
                                    })

                    }
                testCaseTask "hung GPU destruction cannot block client disposal"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let marker = Path.Combine(root, "worker")

                                    use renderer =
                                        new WorkerRenderer(
                                            options,
                                            launch = launch "shutdown" marker,
                                            deadlines = deadlines
                                        )

                                    use! _frame = renderer.Render(request, CancellationToken.None)
                                    let! pid = workerPid marker
                                    let elapsed = Stopwatch.StartNew()
                                    (renderer :> IDisposable).Dispose()
                                    Expect.isLessThan elapsed.Elapsed watchdog "bounded cleanup"
                                    return! waitFor "worker forced exit" (fun () -> exited pid)
                                })

                    }
                testCaseTask "failed GPU destruction is reported after worker exit"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let marker = Path.Combine(root, "worker")

                                    use renderer =
                                        new WorkerRenderer(
                                            options,
                                            launch = launch "shutdown-error" marker,
                                            deadlines = deadlines
                                        )

                                    use! _frame = renderer.Render(request, CancellationToken.None)
                                    let! pid = workerPid marker

                                    Expect.throwsT<IOException>
                                        (fun () -> (renderer :> IDisposable).Dispose())
                                        "failed child cleanup must not be treated as success"

                                    return! waitFor "failed cleanup worker exit" (fun () -> exited pid)
                                })

                    }
                testCaseTask "crashes and mismatched frame dimensions fail before presentation"
                <| fun () ->
                    task {
                        for mode in [ "crash"; "invalid" ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        let marker = Path.Combine(root, "worker")

                                        use renderer =
                                            new WorkerRenderer(
                                                options,
                                                launch = launch mode marker,
                                                deadlines = deadlines
                                            )

                                        do! Galatea.TestSupport.throwsTask<exn> (fun () -> renderOnce renderer) mode

                                        let! pid = workerPid marker
                                        (renderer :> IDisposable).Dispose()
                                        return! waitFor "failed worker exit" (fun () -> exited pid)
                                    })

                    }
                testCaseTask "worker exits after abrupt parent loss during GPU initialization"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let marker = Path.Combine(root, "worker")
                                    use parent = new Process(StartInfo = startInfo [ "--avatar-test-parent"; marker ])
                                    Expect.isTrue (parent.Start()) "parent starts"

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! ready =
                                                        parent.StandardOutput
                                                            .ReadLineAsync()
                                                            .WaitAsync(TimeSpan.FromSeconds 5.)

                                                    Expect.equal ready "ready" "parent holds a live worker"
                                                    let! pid = workerPid marker
                                                    parent.StandardInput.WriteLine "exit"
                                                    parent.StandardInput.Flush()

                                                    do! parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 5.)


                                                    return! waitFor "orphan worker exit" (fun () -> exited pid)

                                                })
                                            (fun () ->
                                                task {
                                                    if not parent.HasExited then
                                                        parent.StandardInput.Close()

                                                        return!
                                                            parent
                                                                .WaitForExitAsync()
                                                                .WaitAsync(TimeSpan.FromSeconds 5.)

                                                }))
                                })

                    }
                testCaseTask "a stuck initializer leaves conversation input and shutdown responsive"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let marker = Path.Combine(root, "worker")
                                    let path = Path.Combine(root, "tui.json")

                                    ClientPresentationFixture.writePreferences
                                        path
                                        { ClientPreferences.defaults with
                                            avatar = Some options }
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

                                        new AvatarView(config, adapter renderer, invalidate)

                                    let running =
                                        TerminalClient.runWithAvatar
                                            factory
                                            device
                                            ignore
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
                                                        waitFor "conversation available" (fun () ->
                                                            device.Contains "Message Galatea")

                                                    let! _ = workerInPhase marker (Some "startup")
                                                    device.Push "retained draft"

                                                    do!
                                                        waitFor "input during GPU initialization" (fun () ->
                                                            device.Contains "retained draft")


                                                    do!
                                                        waitFor "avatar timeout notice" (fun () ->
                                                            device.Contains "Avatar disabled")


                                                    do!
                                                        peer.Notify(
                                                            Notification.Delta(
                                                                "main",
                                                                Some "after-worker",
                                                                false,
                                                                "Conversation still works"
                                                            ),
                                                            cancellation.Token
                                                        )


                                                    return!
                                                        waitFor "stream after timeout" (fun () ->
                                                            device.Contains "Conversation still works")

                                                })
                                            (fun () ->
                                                task {
                                                    cancellation.Cancel()
                                                    return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                                }))

                                    let! pid = workerPid marker
                                    return! waitFor "UI worker exit" (fun () -> exited pid)
                                })

                    } ] ]
