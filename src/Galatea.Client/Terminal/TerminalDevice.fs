namespace Galatea.Terminal

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

type internal WakePipe() =
    let descriptors = Array.zeroCreate<int> 2
    let gate = Lock()
    let mutable disposed = false
    let pulse = [| 1uy |]
    let drain = Array.zeroCreate<byte> 128

    do
        if Libc.pipe descriptors <> 0 then
            raise (IOException "Cannot create terminal wake pipe.")

        try
            let nonblocking = if OperatingSystem.IsMacOS() then 0x4 else 0x800

            for descriptor in descriptors do
                // F_SETFD/FD_CLOEXEC and F_SETFL/O_NONBLOCK on both Unix hosts.
                if Libc.fcntl (descriptor, 2, 1) < 0 || Libc.fcntl (descriptor, 4, nonblocking) < 0 then
                    raise (IOException "Cannot configure terminal wake pipe.")
        with _ ->
            Libc.close descriptors[0] |> ignore
            Libc.close descriptors[1] |> ignore
            reraise ()

    member _.Descriptor = descriptors[0]
    member _.WriteDescriptor = descriptors[1]

    member _.Wake() =
        Galatea.Sync.withLock gate (fun () ->
            if not disposed then
                let mutable written = Libc.writeBytes (descriptors[1], pulse, 1un)

                while written < 0n && Marshal.GetLastPInvokeError() = 4 do
                    written <- Libc.writeBytes (descriptors[1], pulse, 1un)

                if written < 0n then
                    let error = Marshal.GetLastPInvokeError()

                    if error <> 11 && error <> 35 then
                        raise (IOException $"Cannot wake terminal input (errno %d{error})."))

    member _.Drain() =
        let mutable reading = true

        while reading do
            let count = Libc.read (descriptors[0], drain, unativeint drain.Length)

            if count = 0n then
                reading <- false
            elif count < 0n then
                let error = Marshal.GetLastPInvokeError()

                if error = 11 || error = 35 then
                    reading <- false
                elif error <> 4 then
                    raise (IOException "Cannot drain terminal wake pipe.")

    interface IDisposable with
        member _.Dispose() =
            Galatea.Sync.withLock gate (fun () ->
                if not disposed then
                    disposed <- true
                    Libc.close descriptors[0] |> ignore
                    Libc.close descriptors[1] |> ignore)

type internal TerminalReader(input: int) =
    let stop = new CancellationTokenSource()
    let wake = new WakePipe()
    let buffer = Array.zeroCreate<byte> 8192

    let requests =
        new BlockingCollection<CancellationToken * TaskCompletionSource<byte array>>(1)

    let mutable disposed = 0

    let read (cancellation: CancellationToken) =
        use _cancel = cancellation.Register(fun () -> wake.Wake())
        use _stop = stop.Token.Register(fun () -> wake.Wake())

        let descriptors =
            [|
                PollDescriptor(Descriptor = input, Events = 1s)
                PollDescriptor(Descriptor = wake.Descriptor, Events = 1s)
            |]

        let mutable result = None

        while result.IsNone do
            stop.Token.ThrowIfCancellationRequested()
            cancellation.ThrowIfCancellationRequested()
            descriptors[0].Returned <- 0s
            descriptors[1].Returned <- 0s
            let ready = Libc.poll (descriptors, -1)

            if ready < 0 then
                if Marshal.GetLastPInvokeError() <> 4 then
                    raise (IOException "Cannot wait for terminal input.")
            else
                if descriptors[1].Returned <> 0s then
                    wake.Drain()

                stop.Token.ThrowIfCancellationRequested()
                cancellation.ThrowIfCancellationRequested()

                if descriptors[0].Returned <> 0s then
                    let count = Libc.read (input, buffer, unativeint buffer.Length)

                    if count >= 0n then
                        result <- Some(Array.sub buffer 0 (int count))
                    else
                        let error = Marshal.GetLastPInvokeError()

                        if error <> 4 && error <> 11 && error <> 35 then
                            raise (IOException "Cannot read from the terminal.")

        result.Value

    let thread =
        Thread(
            ThreadStart(fun () ->
                for cancellation, reply in requests.GetConsumingEnumerable() do
                    try
                        reply.SetResult(read cancellation)
                    with
                    | :? OperationCanceledException as error -> reply.SetCanceled error.CancellationToken
                    // boundary: Report a native read failure to the UI loop that owns the device.
                    | error -> reply.SetException error)
        )

    do
        thread.IsBackground <- true
        thread.Name <- "terminal-input"

        try
            thread.Start()
        with _ ->
            requests.Dispose()
            stop.Dispose()
            (wake :> IDisposable).Dispose()
            reraise ()

    member _.Wake() = wake.Wake()

    member _.Read cancellation =
        let reply =
            TaskCompletionSource<byte array>(TaskCreationOptions.RunContinuationsAsynchronously)

        if not (requests.TryAdd((cancellation, reply))) then
            invalidOp "Terminal input already has a read queued."

        reply.Task

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                stop.Cancel()
                requests.CompleteAdding()
                thread.Join()
                requests.Dispose()
                stop.Dispose()
                (wake :> IDisposable).Dispose()

/// A Unix terminal on standard input and output. It uses the terminal
/// directly rather than System.Console, whose input handling changes terminal
/// modes on its own.
type UnixTerminalDevice() =
    let input = 0
    let output = 1
    let mutable writer = -1
    let resized = Event<unit>()
    let original = Array.zeroCreate<byte> 256
    let mutable raw = false
    let gate = Lock()
    let mutable registration: PosixSignalRegistration option = None
    let mutable reader: TerminalReader option = None
    let mutable disposed = false

    let sizeRequest = if OperatingSystem.IsMacOS() then 0x40087468un else 0x5413un

    let restore () =
        if raw && Libc.tcsetattr (input, 0, original) <> 0 then
            Some(Marshal.GetLastPInvokeError())
        else
            raw <- false
            None

    let onExit = EventHandler(fun _ _ -> Galatea.Sync.withLock gate (restore >> ignore))
    do AppDomain.CurrentDomain.ProcessExit.AddHandler onExit

    let mutable stopping: TaskCompletionSource<unit> option = None

    let rec afterStop action =
        let admission =
            Galatea.Sync.withLock gate (fun () ->
                match stopping with
                | Some pending -> Error pending.Task
                | None -> Ok(action ()))

        match admission with
        | Ok result -> result
        | Error pending ->
            pending.GetAwaiter().GetResult()
            afterStop action

    let beginStop () =
        let finished =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        stopping <- Some finished
        let resources = registration, reader, writer
        registration <- None
        reader <- None
        writer <- -1
        finished, resources

    let finishStop
        (
            finished: TaskCompletionSource<unit>,
            (activeRegistration: PosixSignalRegistration option, activeReader, activeWriter)
        ) =
        try
            try
                activeRegistration |> Option.iter _.Dispose()
            finally
                activeReader |> Option.iter (fun active -> (active :> IDisposable).Dispose())
        finally
            Galatea.Sync.withLock gate (fun () ->
                try
                    if activeWriter >= 0 then
                        Libc.close activeWriter |> ignore

                    match restore () with
                    | Some error -> raise (IOException $"Cannot restore terminal settings (errno %d{error}).")
                    | None -> ()
                finally
                    stopping <- None
                    finished.SetResult())

    let stopDevice () = afterStop beginStop |> finishStop

    let writeOutput (output: TerminalOutput, cancellation: CancellationToken) =
        if writer < 0 then
            invalidOp "Terminal output is not started."

        if output.Length > 0 then
            output.WithUtf8(fun rented byteLen ->
                let mutable descriptor = PollDescriptor(Descriptor = writer, Events = 4s)
                let mutable offset = 0

                while offset < byteLen do
                    cancellation.ThrowIfCancellationRequested()

                    let written =
                        Libc.write (writer, &rented[offset], unativeint (min 32768 (byteLen - offset)))

                    if written > 0n then
                        offset <- offset + int written
                    else
                        let error = Marshal.GetLastPInvokeError()

                        if written < 0n && error = 4 then
                            ()
                        elif written < 0n && (error = 11 || error = 35) then
                            descriptor.Returned <- 0s
                            let ready = Libc.pollOne (&descriptor, 25)

                            if ready < 0 && Marshal.GetLastPInvokeError() <> 4 then
                                raise (IOException "Cannot wait for terminal output.")
                        else
                            raise (IOException $"Cannot write to the terminal (errno %d{error})."))

    interface ITerminalOutputDevice with
        member _.WriteOutput(output, cancellation) = writeOutput (output, cancellation)

    /// Whether standard input and output are both terminals.
    static member Available = Libc.isatty 0 = 1 && Libc.isatty 1 = 1

    interface ITerminalDevice with
        member _.Size =
            let mutable size = WindowSize()

            if
                Libc.ioctl (output, sizeRequest, &size) = 0
                && size.Columns > 0us
                && size.Rows > 0us
            then
                struct (int size.Columns, int size.Rows)
            else
                struct (80, 24)

        member _.Start() =
            let rollback =
                afterStop (fun () ->
                    ObjectDisposedException.ThrowIf(disposed, "UnixTerminalDevice")

                    try
                        if not raw then
                            if Libc.tcgetattr (input, original) <> 0 then
                                raise (IOException "Cannot read terminal settings.")

                            let settings = Array.copy original
                            Libc.cfmakeraw settings

                            if Libc.tcsetattr (input, 0, settings) <> 0 then
                                raise (IOException "Cannot enter raw terminal mode.")

                            raw <- true

                        if writer < 0 then
                            let path = Array.zeroCreate<byte> 1024

                            if Libc.ttyname_r (output, path, unativeint path.Length) <> 0 then
                                raise (IOException "Cannot resolve the output terminal.")

                            // A separate open description avoids changing stdout flags
                            // shared with the parent shell. O_WRONLY | O_NONBLOCK |
                            // O_NOCTTY | O_CLOEXEC use the host's constants.
                            let flags =
                                if OperatingSystem.IsMacOS() then
                                    0x1 ||| 0x4 ||| 0x20000 ||| 0x1000000
                                else
                                    0x1 ||| 0x800 ||| 0x100 ||| 0x80000

                            writer <- Libc.openBytes (path, flags)

                            if writer < 0 then
                                raise (IOException "Cannot open cancellable terminal output.")

                        if reader.IsNone then
                            reader <- Some(new TerminalReader(input))

                        if registration.IsNone then
                            let active = reader.Value

                            registration <-
                                Some(
                                    PosixSignalRegistration.Create(
                                        PosixSignal.SIGWINCH,
                                        fun context ->
                                            context.Cancel <- true
                                            active.Wake()
                                            resized.Trigger()
                                    )
                                )

                        None
                    // boundary: Claim partially started resources before another start can enter.
                    with error ->
                        Some(ExceptionDispatchInfo.Capture error, beginStop ()))

            match rollback with
            | Some(failure, resources) ->
                try
                    finishStop resources
                // boundary: Keep the start failure if rolling back the terminal fails too.
                with rollbackFailure ->
                    raise (AggregateException(failure.SourceException, rollbackFailure))

                failure.Throw()
            | None -> ()

        member _.Stop() = stopDevice ()

        member _.Read(cancellation) =
            Galatea.Sync.withLock gate (fun () ->
                match reader with
                | Some active -> active.Read cancellation
                | None -> invalidOp "Terminal input is not started.")

        member _.Write(text, cancellation) =
            writeOutput (TerminalOutput.Text text, cancellation)

        [<CLIEvent>]
        member _.Resized = resized.Publish

    interface IDisposable with
        member _.Dispose() =
            Galatea.Sync.withLock gate (fun () -> disposed <- true)

            try
                stopDevice ()
            finally
                AppDomain.CurrentDomain.ProcessExit.RemoveHandler onExit

module TerminalDevice =
    /// The terminal of this process, or an error when it has none.
    let console () : Result<ITerminalDevice, string> =
        if Console.IsInputRedirected || Console.IsOutputRedirected then
            Error "An interactive terminal is required."
        elif UnixTerminalDevice.Available then
            Ok(new UnixTerminalDevice() :> ITerminalDevice)
        else
            Error "Standard input and output are not a terminal."
