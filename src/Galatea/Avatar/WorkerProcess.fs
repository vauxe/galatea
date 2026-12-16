namespace Galatea.Avatar

open System
open System.Buffers
open System.Buffers.Binary
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.IO.Pipes
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Terminal

type internal IWorkerRenderer =
    inherit IDisposable
    abstract Camera: WorkerCamera
    abstract Render: SceneState * int * int * int * int * GraphicsScrim list -> RenderedViewport

type internal WorkerDeadlines =
    {
        Startup: TimeSpan
        Frame: TimeSpan
        Shutdown: TimeSpan
    }

module internal WorkerProcess =
    let argument = "--avatar-worker"

    let startInfo pipe =
        let info =
            ProcessStartInfo(
                nonNull Environment.ProcessPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        if Path.GetFileName info.FileName = "dotnet" then
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "galatea.dll"))
        elif
            Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
            && Path.GetFileName info.FileName <> "galatea"
        then
            info.FileName <- Path.Combine(AppContext.BaseDirectory, "galatea")

        info.ArgumentList.Add argument
        info.ArgumentList.Add pipe
        info

    let pipeOptions = PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly

    let deadlines =
        {
            Startup = TimeSpan.FromSeconds 30.
            Frame = TimeSpan.FromSeconds 10.
            Shutdown = TimeSpan.FromSeconds 2.
        }

    let observe (work: Task) =
        work.ContinueWith(
            (fun (finished: Task) -> finished.Exception |> ignore),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted
            ||| TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    let private readControl stream limit token =
        WorkerProtocol.read stream limit token (fun kind body -> kind, body.ToArray())

    let private killSelf () =
        use current = Process.GetCurrentProcess()
        current.Kill()

    /// The pipe reader remains active during native calls, including disposal.
    /// Parent loss kills this dedicated process without running GPU cleanup.
    let run pipeName (create: AvatarOptions -> IWorkerRenderer) =
        task {
            use pipe =
                new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, pipeOptions)

            use startup = new CancellationTokenSource(deadlines.Startup)
            do! pipe.ConnectAsync startup.Token
            let! kind, body = readControl pipe WorkerProtocol.controlLimit startup.Token

            if kind <> WorkerProtocol.initialize then
                raise (InvalidDataException "Expected avatar initialization.")

            use json = JsonDocument.Parse(ReadOnlyMemory<byte> body)

            let options =
                AvatarOptions.parse json.RootElement
                |> Option.defaultWith (fun () -> invalidOp "Missing avatar options.")

            let requests =
                Channel.CreateBounded<byte array>(BoundedChannelOptions(1, SingleReader = true, SingleWriter = true))

            let completion =
                TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

            let incoming =
                task {
                    let mutable stopping = false

                    while true do
                        let! kind, body = readControl pipe WorkerProtocol.requestLimit CancellationToken.None

                        if kind = WorkerProtocol.stop && body.Length = 0 && not stopping then
                            stopping <- true
                            requests.Writer.TryComplete() |> ignore
                        elif kind <> WorkerProtocol.render || stopping || not (requests.Writer.TryWrite body) then
                            raise (InvalidDataException "Invalid or queued avatar request.")
                }

            observe incoming

            let report (error: exn) =
                try
                    use timeout = new CancellationTokenSource(deadlines.Shutdown)
                    let detail = error.Message.Substring(0, min error.Message.Length 1024)

                    WorkerProtocol.write pipe WorkerProtocol.error (Encoding.UTF8.GetBytes detail) timeout.Token
                    |> fun work -> work.GetAwaiter().GetResult()
                // boundary: Best-effort report to the parent; the original failure still ends the worker.
                with _ ->
                    ()

            let worker =
                Thread(
                    ThreadStart(fun () ->
                        let mutable status = 0

                        try
                            use renderer = create options

                            try
                                WorkerProtocol.write
                                    pipe
                                    WorkerProtocol.camera
                                    (WorkerProtocol.encodeCamera renderer.Camera)
                                    CancellationToken.None
                                |> fun work -> work.GetAwaiter().GetResult()

                                while requests.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult() do
                                    let mutable request = Unchecked.defaultof<byte array>

                                    if requests.Reader.TryRead(&request) then
                                        let state, columns, rows, cellPixelWidth, cellPixelHeight, scrims =
                                            WorkerProtocol.decodeRequest request

                                        use frame =
                                            renderer.Render(
                                                state,
                                                columns,
                                                rows,
                                                cellPixelWidth,
                                                cellPixelHeight,
                                                scrims
                                            )

                                        WorkerProtocol.writeFrame pipe frame CancellationToken.None
                                        |> fun work -> work.GetAwaiter().GetResult()
                            // boundary: GPU render loop thread boundary reports failure over the pipe before disposing renderer.
                            with error ->
                                status <- 2
                                report error
                        // boundary: GPU worker thread root catches creation or disposal failure and sets exit status.
                        with error ->
                            status <- 2
                            report error

                        completion.TrySetResult status |> ignore)
                )

            worker.IsBackground <- true
            worker.Name <- "Avatar GPU"
            worker.Start()
            let! finished = Task.WhenAny(completion.Task :> Task, incoming :> Task)

            if obj.ReferenceEquals(finished, completion.Task) then
                return! completion.Task
            else
                // Do not join a thread that may be stuck inside the driver.
                killSelf ()
                return 2
        }

    let private crcTable =
        Array.init 256 (fun idx ->
            let mutable c = uint32 idx

            for _ in 1..8 do
                c <- (c >>> 1) ^^^ (if c &&& 1u = 1u then 0xedb88320u else 0u)

            c)

    let private pngSignature = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
    let private ihdrTag = "IHDR"B
    let private idatTag = "IDAT"B
    let private iendTag = "IEND"B

    type private PngScratch() =
        let pngStream = new MemoryStream(65536)
        let compressedStream = new MemoryStream(65536)
        let headerBuf = Array.zeroCreate<byte> 4
        let ihdr = Array.zeroCreate<byte> 13
        let mutable filteredBuf = Array.empty<byte>

        let writeBigEndian (value: int) =
            BinaryPrimitives.WriteInt32BigEndian(headerBuf.AsSpan(), value)
            pngStream.Write(headerBuf, 0, 4)

        let writeChunk (typeBytes: byte array) (data: byte array) (count: int) =
            writeBigEndian count
            pngStream.Write(typeBytes, 0, 4)

            if count > 0 then
                pngStream.Write(data, 0, count)

            let mutable crc = 0xffffffffu
            crc <- (crc >>> 8) ^^^ crcTable[int ((crc ^^^ uint32 typeBytes[0]) &&& 0xffu)]
            crc <- (crc >>> 8) ^^^ crcTable[int ((crc ^^^ uint32 typeBytes[1]) &&& 0xffu)]
            crc <- (crc >>> 8) ^^^ crcTable[int ((crc ^^^ uint32 typeBytes[2]) &&& 0xffu)]
            crc <- (crc >>> 8) ^^^ crcTable[int ((crc ^^^ uint32 typeBytes[3]) &&& 0xffu)]

            for i = 0 to count - 1 do
                crc <- (crc >>> 8) ^^^ crcTable[int ((crc ^^^ uint32 data[i]) &&& 0xffu)]

            writeBigEndian (int (~~~crc))

        member _.EncodeUtf8 (width: int) (height: int) (samples: uint32 array) =
            let rowStride = 1 + width * 3
            let totalFiltered = height * rowStride

            if filteredBuf.Length < totalFiltered then
                filteredBuf <- Array.zeroCreate<byte> totalFiltered

            for y = 0 to height - 1 do
                let mutable prevR, prevG, prevB = 0uy, 0uy, 0uy
                let rowBase = y * width * 2
                let mutable outIdx = y * rowStride
                filteredBuf[outIdx] <- 1uy // PNG Sub filter yields smaller compressed stage gradients.
                outIdx <- outIdx + 1

                for x = 0 to width - 1 do
                    let word = samples[rowBase + x * 2]
                    let r = byte word
                    let g = byte (word >>> 8)
                    let b = byte (word >>> 16)
                    filteredBuf[outIdx] <- r - prevR
                    filteredBuf[outIdx + 1] <- g - prevG
                    filteredBuf[outIdx + 2] <- b - prevB
                    outIdx <- outIdx + 3
                    prevR <- r
                    prevG <- g
                    prevB <- b

            compressedStream.SetLength 0L
            compressedStream.Position <- 0L

            do
                use zlib = new ZLibStream(compressedStream, CompressionLevel.Fastest, true)
                zlib.Write(filteredBuf, 0, totalFiltered)

            pngStream.SetLength 0L
            pngStream.Position <- 0L
            pngStream.Write(pngSignature, 0, 8)
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width)
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height)
            ihdr[8] <- 8uy
            ihdr[9] <- 2uy
            writeChunk ihdrTag ihdr 13
            writeChunk idatTag (compressedStream.GetBuffer()) (int compressedStream.Length)
            writeChunk iendTag Array.empty 0

            let pngLen = int pngStream.Length
            let utf8Len = Buffers.Text.Base64.GetMaxEncodedToUtf8Length pngLen
            let rentedUtf8 = ArrayPool<byte>.Shared.Rent utf8Len
            let mutable consumed = 0
            let mutable written = 0

            try
                Buffers.Text.Base64.EncodeToUtf8(
                    ReadOnlySpan<byte>(pngStream.GetBuffer(), 0, pngLen),
                    rentedUtf8.AsSpan(0, utf8Len),
                    &consumed,
                    &written
                )
                |> ignore

                struct (rentedUtf8, written)
            with _ ->
                ArrayPool<byte>.Shared.Return rentedUtf8
                reraise ()

        interface IDisposable with
            member _.Dispose() =
                compressedStream.Dispose()
                pngStream.Dispose()

    type private GraphicsTintScratch() =
        let red = Array.zeroCreate<uint32> 256
        let green = Array.zeroCreate<uint32> 256
        let blue = Array.zeroCreate<uint32> 256

        member _.Apply columns rows (scrims: GraphicsScrim list) width height (samples: uint32 array) =
            let subtract (covered: Rect) (area: Rect) =
                let overlap = area.Intersect covered

                if overlap.Width = 0 || overlap.Height = 0 then
                    [ area ]
                else
                    [
                        if area.Y < overlap.Y then
                            { area with
                                Height = overlap.Y - area.Y
                            }
                        if overlap.Bottom < area.Bottom then
                            { area with
                                Y = overlap.Bottom
                                Height = area.Bottom - overlap.Bottom
                            }
                        if area.X < overlap.X then
                            { overlap with
                                X = area.X
                                Width = overlap.X - area.X
                            }
                        if overlap.Right < area.Right then
                            { overlap with
                                X = overlap.Right
                                Width = area.Right - overlap.Right
                            }
                    ]

            let mutable covered = []

            for scrim in List.sortByDescending _.Amount scrims do
                let x = scrim.Column * width / columns
                let y = scrim.Row * height / rows

                let area =
                    {
                        X = x
                        Y = y
                        Width = (scrim.Column + scrim.Columns) * width / columns - x
                        Height = (scrim.Row + scrim.Rows) * height / rows - y
                    }

                let visible =
                    List.fold (fun regions prior -> List.collect (subtract prior) regions) [ area ] covered

                if not visible.IsEmpty then
                    covered <- area :: covered
                    let struct (r, g, b) = scrim.Tint
                    let amount = scrim.Amount

                    let redTint, greenTint, blueTint =
                        float r * amount, float g * amount, float b * amount

                    for channel = 0 to 255 do
                        let source = float channel * (1. - amount)
                        red[channel] <- uint32 (Math.Round(source + redTint))
                        green[channel] <- uint32 (Math.Round(source + greenTint)) <<< 8
                        blue[channel] <- uint32 (Math.Round(source + blueTint)) <<< 16

                    for region in visible do
                        for y = region.Y to region.Bottom - 1 do
                            for x = region.X to region.Right - 1 do
                                let i = (y * width + x) * 2
                                let word = samples[i]

                                samples[i] <-
                                    (word &&& 0xff000000u)
                                    ||| red[int (byte word)]
                                    ||| green[int (byte (word >>> 8))]
                                    ||| blue[int (byte (word >>> 16))]

    let internal tintGraphics columns rows scrims width height samples =
        GraphicsTintScratch().Apply columns rows scrims width height samples

    type internal GraphicsEncoder() =
        let tint = GraphicsTintScratch()
        let mutable key: struct (int * int * GraphicsFormat) voption = ValueNone
        let mutable rgb = Array.empty<uint32>
        let mutable payload = Array.empty<byte>
        let mutable payloadLength = 0

        member _.Encode budget columns rows scrims format encode width height (samples: uint32 array) =
            tint.Apply columns rows scrims width height samples

            let count = width * height

            let mutable same =
                match key with
                | ValueSome(struct (w, h, f)) -> w = width && h = height && f = format
                | ValueNone -> false

            let mutable i = 0

            while same && i < count do
                same <- rgb[i] = (samples[i * 2] &&& 0x00ffffffu)
                i <- i + 1

            if same && payloadLength <= budget then
                let bytes = ArrayPool<byte>.Shared.Rent payloadLength
                payload.AsSpan(0, payloadLength).CopyTo(bytes.AsSpan())
                ValueSome(struct (bytes, payloadLength))
            else
                match encode width height samples with
                | ValueNone -> ValueNone
                | ValueSome(struct (bytes, length)) when length > budget ->
                    ArrayPool<byte>.Shared.Return bytes
                    ValueNone
                | ValueSome(struct (bytes, length)) ->
                    try
                        let nextRgb = if rgb.Length < count then Array.zeroCreate count else rgb

                        let nextPayload =
                            if payload.Length < length then
                                Array.zeroCreate length
                            else
                                payload

                        for pixel = 0 to count - 1 do
                            nextRgb[pixel] <- samples[pixel * 2] &&& 0x00ffffffu

                        bytes.AsSpan(0, length).CopyTo(nextPayload.AsSpan())
                        rgb <- nextRgb
                        payload <- nextPayload
                        payloadLength <- length
                        key <- ValueSome(struct (width, height, format))
                        ValueSome(struct (bytes, length))
                    with _ ->
                        ArrayPool<byte>.Shared.Return bytes
                        reraise ()

    let private create options =
        let model = ModelLoader.load options.Model
        let face, bounds = Camera.faceAnchor model, Camera.fullBounds model
        let height = model.Height
        let pngScratch = new PngScratch()
        let sixelEncoder = SixelCodec.Encoder()
        let graphics = GraphicsEncoder()

        let renderer =
            new StageRenderer.Renderer(model, motionProfile = "authored", bounds = bounds)

        let camera =
            {
                Description = renderer.Description
                IsSoftware = renderer.IsSoftware
                Face = face
                Height = height
                Bounds = bounds
            }

        { new IWorkerRenderer with
            member _.Camera = camera

            member _.Render(state, columns, rows, cellPixelWidth, cellPixelHeight, scrims) =
                let budget = WorkerProtocol.graphicsPayloadLimit columns rows

                let encode format =
                    graphics.Encode budget columns rows scrims format

                match state.Mode with
                | AvatarRenderMode.Graphics ->
                    renderer.RenderGraphicsFrame(
                        state,
                        columns,
                        rows,
                        cellPixelWidth,
                        cellPixelHeight,
                        encode GraphicsFormat.KittyPng (fun w h pixels -> ValueSome(pngScratch.EncodeUtf8 w h pixels)),
                        maximumPixels = max 1 ((budget - 65536) / 5),
                        graphicsFormat = GraphicsFormat.KittyPng
                    )
                | AvatarRenderMode.Sixel ->
                    renderer.RenderGraphicsFrame(
                        state,
                        columns,
                        rows,
                        cellPixelWidth,
                        cellPixelHeight,
                        encode GraphicsFormat.SixelDcs (sixelEncoder.EncodeUtf8 budget),
                        graphicsFormat = GraphicsFormat.SixelDcs
                    )
                | AvatarRenderMode.Cell _ -> renderer.RenderFrame(state, columns, rows)

            member _.Dispose() =
                (pngScratch :> IDisposable).Dispose()
                (renderer :> IDisposable).Dispose()
        }

    let tryRun arguments =
        match arguments with
        | [| flag; pipe |] when flag = argument -> Some(run pipe create |> fun work -> work.GetAwaiter().GetResult())
        | _ -> None

/// One render worker owns Render; the UI owns camera updates and presentation.
type internal IAvatarRenderer =
    abstract CloseAsync: CancellationToken -> Task
    abstract Description: string
    abstract IsSoftware: bool
    abstract ModelHeight: float32
    abstract Render: FrameRequest * CancellationToken -> Task<RenderedViewport>
    abstract Pan: int * int * int * int * SceneState -> SceneState

/// Construction is pure; the render coordinator starts and initializes the child.
/// The client process uses no native renderer, model loader, or GPU resource.
type internal WorkerRenderer(options: AvatarOptions, ?launch: string -> ProcessStartInfo, ?deadlines: WorkerDeadlines) =
    let deadlines = defaultArg deadlines WorkerProcess.deadlines

    let launch = defaultArg launch WorkerProcess.startInfo

    let lifecycle = Lock()

    [<VolatileField>]
    let mutable metadata: WorkerCamera option = None

    let mutable launchReceipt =
        Task.FromResult<(NamedPipeServerStream * Process) option> None

    let mutable cleanup: Lazy<Task> option = None
    let mutable rendering = false

    let requireOpen () =
        ObjectDisposedException.ThrowIf(cleanup.IsSome, "WorkerRenderer")

    let closeLocked force (grace: CancellationToken option) =
        match cleanup with
        | Some work -> work
        | None ->
            let receipt = launchReceipt
            let graceful = not force && not rendering && metadata.IsSome

            let work =
                lazy
                    (task {
                        let! resources = receipt

                        match resources with
                        | None -> ()
                        | Some(connection, workerProcess) ->
                            use connection = connection
                            use workerProcess = workerProcess

                            if graceful then
                                use timeout =
                                    match grace with
                                    | Some token -> CancellationTokenSource.CreateLinkedTokenSource token
                                    | None -> new CancellationTokenSource()

                                timeout.CancelAfter deadlines.Shutdown
                                let mutable stopped = false

                                try
                                    do! WorkerProtocol.write connection WorkerProtocol.stop [||] timeout.Token
                                    do! workerProcess.WaitForExitAsync(timeout.Token)
                                    stopped <- true
                                // boundary: Best-effort graceful stop; the caller escalates when the worker did not stop.
                                with
                                | :? OperationCanceledException
                                | :? IOException
                                | :? ObjectDisposedException -> ()

                                if stopped && workerProcess.ExitCode <> 0 then
                                    raise (
                                        IOException($"Avatar worker cleanup failed (exit {workerProcess.ExitCode}).")
                                    )

                            try
                                if not workerProcess.HasExited then
                                    workerProcess.Kill true
                            with :? InvalidOperationException when workerProcess.HasExited ->
                                ()

                            use exitDeadline = new CancellationTokenSource(deadlines.Shutdown)
                            do! workerProcess.WaitForExitAsync(exitDeadline.Token)
                    }
                    :> Task)

            cleanup <- Some work
            work

    let close force grace =
        let work = Galatea.Sync.withLock lifecycle (fun () -> closeLocked force grace)
        work.Value

    let receive (connection: Stream) expected limit token =
        task {
            let! kind, body =
                WorkerProtocol.read connection limit token (fun kind body -> kind, body.ToArray())

            if kind = WorkerProtocol.error then
                raise (IOException("Avatar worker: " + Encoding.UTF8.GetString body))

            if kind <> expected then
                raise (InvalidDataException "Unexpected avatar worker response.")

            return body
        }

    let start (token: CancellationToken) =
        task {
            let prefix =
                if OperatingSystem.IsMacOS() then
                    "/private/tmp/galatea-avatar-"
                else
                    "galatea-avatar-"

            let name = prefix + Guid.NewGuid().ToString("N")

            let info = launch name

            let started =
                TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)

            Galatea.Sync.withLock lifecycle (fun () ->
                requireOpen ()
                token.ThrowIfCancellationRequested()
                launchReceipt <- started.Task)

            // Shutdown can claim the startup receipt before the OS returns the child.
            let mutable resources = None

            let connection =
                try
                    let pipe =
                        new NamedPipeServerStream(
                            name,
                            PipeDirection.InOut,
                            1,
                            PipeTransmissionMode.Byte,
                            WorkerProcess.pipeOptions
                        )

                    let child =
                        try
                            match Process.Start info with
                            | null -> invalidOp "Avatar worker did not start."
                            | running -> running
                        with _ ->
                            pipe.Dispose()
                            reraise ()

                    resources <- Some(pipe, child)
                    child.StandardInput.Close()

                    child.StandardOutput.BaseStream.CopyToAsync(Stream.Null)
                    |> WorkerProcess.observe

                    child.StandardError.BaseStream.CopyToAsync(Stream.Null) |> WorkerProcess.observe

                    Galatea.Sync.withLock lifecycle requireOpen
                    pipe
                finally
                    started.SetResult resources

            use timeout = CancellationTokenSource.CreateLinkedTokenSource token
            timeout.CancelAfter deadlines.Startup

            try
                do! connection.WaitForConnectionAsync timeout.Token

                let body =
                    AvatarOptions.toJson (Some options)
                    |> fun json -> Encoding.UTF8.GetBytes(json.GetRawText())

                if body.Length > WorkerProtocol.controlLimit then
                    invalidOp "Avatar options exceed the worker message limit."

                do! WorkerProtocol.write connection WorkerProtocol.initialize body timeout.Token

                let! body =
                    receive connection WorkerProtocol.camera WorkerProtocol.controlLimit timeout.Token

                let camera = WorkerProtocol.decodeCamera body

                Galatea.Sync.withLock lifecycle (fun () ->
                    requireOpen ()
                    metadata <- Some camera)
            with :? OperationCanceledException when not token.IsCancellationRequested ->
                raise (TimeoutException "Avatar worker initialization timed out.")
        }

    member _.Description =
        metadata |> Option.map _.Description |> Option.defaultValue "Starting renderer"

    member _.IsSoftware = metadata |> Option.exists _.IsSoftware

    member _.ModelHeight = metadata |> Option.map _.Height |> Option.defaultValue 0.f

    member _.Pan(width, height, dx, dy, state) =
        match metadata with
        | Some camera -> Camera.pan camera.Face camera.Height camera.Bounds width height dx dy state
        | None -> state

    member _.Render(request: FrameRequest, token: CancellationToken) =
        task {
            Galatea.Sync.withLock lifecycle (fun () ->
                requireOpen ()

                if rendering then
                    invalidOp "The avatar renderer already has a frame in progress."

                rendering <- true)

            try
                try
                    token.ThrowIfCancellationRequested()

                    if metadata.IsNone then
                        do! start token

                    let! resources =
                        Galatea.Sync.withLock lifecycle (fun () ->
                            requireOpen ()
                            launchReceipt)

                    let connection =
                        match resources with
                        | Some(pipe, _) -> pipe
                        | None -> invalidOp "Avatar worker has not started."

                    use timeout = CancellationTokenSource.CreateLinkedTokenSource token
                    timeout.CancelAfter deadlines.Frame

                    try
                        do!
                            WorkerProtocol.write
                                connection
                                WorkerProtocol.render
                                (WorkerProtocol.encodeRequest request)
                                timeout.Token

                        let limit =
                            if
                                request.State.Mode = AvatarRenderMode.Graphics
                                || request.State.Mode = AvatarRenderMode.Sixel
                            then
                                WorkerProtocol.maximumGraphicsFrameBytes
                            else
                                max 4096 (WorkerProtocol.dimensions request.Columns request.Rows)

                        return!
                            WorkerProtocol.read connection limit timeout.Token (fun kind body ->
                                if kind = WorkerProtocol.error then
                                    raise (IOException("Avatar worker: " + Encoding.UTF8.GetString body.Span))

                                WorkerProtocol.decodeFrameWithKind kind request.Columns request.Rows body)
                    with :? OperationCanceledException when not token.IsCancellationRequested ->
                        return raise (TimeoutException "Avatar worker rendering timed out.")
                with error ->
                    close true None |> WorkerProcess.observe
                    ExceptionDispatchInfo.Throw error
                    return raise error
            finally
                Galatea.Sync.withLock lifecycle (fun () -> rendering <- false)
        }

    member _.CloseAsync() = close false None

    interface IAvatarRenderer with
        member this.Description = this.Description
        member this.IsSoftware = this.IsSoftware
        member this.ModelHeight = this.ModelHeight
        member this.Render(request, token) = this.Render(request, token)
        member this.Pan(width, height, dx, dy, state) = this.Pan(width, height, dx, dy, state)
        member _.CloseAsync(grace) = close false (Some grace)

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.CloseAsync())
