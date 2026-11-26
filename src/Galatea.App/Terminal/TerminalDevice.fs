namespace Galatea.Terminal

open System
open System.Buffers
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks

[<Struct; StructLayout(LayoutKind.Sequential)>]
type internal WindowSize =
    val mutable Rows: uint16
    val mutable Columns: uint16
    val mutable PixelWidth: uint16
    val mutable PixelHeight: uint16

[<Struct; StructLayout(LayoutKind.Sequential)>]
type internal PollDescriptor =
    val mutable Descriptor: int
    val mutable Events: int16
    val mutable Returned: int16

module internal Libc =
    [<DllImport("libc", SetLastError = true)>]
    extern int tcgetattr(int descriptor, byte[] settings)

    [<DllImport("libc", SetLastError = true)>]
    extern int tcsetattr(int descriptor, int action, byte[] settings)

    [<DllImport("libc")>]
    extern void cfmakeraw(byte[] settings)

    [<DllImport("libc", SetLastError = true)>]
    extern int ioctl(int descriptor, unativeint request, WindowSize& size)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int descriptor, byte[] buffer, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint write(int descriptor, nativeint buffer, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern int ttyname_r(int descriptor, byte[] buffer, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern int ``open``(string path, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int descriptor)

    [<DllImport("libc", SetLastError = true)>]
    extern int poll([<In; Out>] PollDescriptor[] descriptors, unativeint count, int timeout)

    [<DllImport("libc", SetLastError = true)>]
    extern int isatty(int descriptor)

type private TerminalReader(read: CancellationToken -> CancellationToken -> byte array) =
    let stop = new CancellationTokenSource()

    let requests =
        new BlockingCollection<CancellationToken * TaskCompletionSource<byte array>>(1)

    let thread =
        Thread(
            ThreadStart(fun () ->
                for cancellation, reply in requests.GetConsumingEnumerable() do
                    try
                        reply.SetResult(read stop.Token cancellation)
                    with
                    | :? OperationCanceledException as error -> reply.SetCanceled error.CancellationToken
                    // boundary: Report a native read failure to the UI loop that owns the device.
                    | error -> reply.SetException error)
        )

    do
        thread.IsBackground <- true
        thread.Name <- "terminal-input"
        thread.Start()

    member _.Read cancellation =
        let reply =
            TaskCompletionSource<byte array>(TaskCreationOptions.RunContinuationsAsynchronously)

        if not (requests.TryAdd((cancellation, reply))) then
            invalidOp "Terminal input already has a read queued."

        reply.Task

    interface IDisposable with
        member _.Dispose() =
            stop.Cancel()
            requests.CompleteAdding()
            thread.Join()
            requests.Dispose()
            stop.Dispose()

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
    let gate = obj ()
    let mutable registration: PosixSignalRegistration option = None
    let mutable reader: TerminalReader option = None
    let buffer = Array.zeroCreate<byte> 8192

    let sizeRequest = if OperatingSystem.IsMacOS() then 0x40087468un else 0x5413un

    let restore () =
        lock gate (fun () ->
            if raw then
                Libc.tcsetattr (input, 0, original) |> ignore
                raw <- false)

    let read (stop: CancellationToken) (cancellation: CancellationToken) =
        let descriptors = [| PollDescriptor(Descriptor = input, Events = 1s) |]
        let mutable result = None

        // Poll briefly so cancellation, such as a terminal handoff, stops reading.
        while result.IsNone do
            stop.ThrowIfCancellationRequested()
            cancellation.ThrowIfCancellationRequested()
            descriptors[0].Returned <- 0s

            let ready = Libc.poll (descriptors, 1un, 50)

            if ready < 0 && Marshal.GetLastPInvokeError() <> 4 then
                raise (IOException "Cannot wait for terminal input.")
            elif ready > 0 then
                let count = Libc.read (input, buffer, unativeint buffer.Length)

                if count > 0n then
                    result <- Some(Array.sub buffer 0 (int count))
                elif count = 0n then
                    result <- Some [||]
                elif
                    match Marshal.GetLastPInvokeError() with
                    | 4 -> false
                    | 11 when OperatingSystem.IsLinux() -> false
                    | 35 when OperatingSystem.IsMacOS() -> false
                    | _ -> true
                then
                    raise (IOException "Cannot read from the terminal.")

        result.Value

    do AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> restore ())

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
            lock gate (fun () ->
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

                    let length = Array.IndexOf(path, 0uy)
                    // A separate open description avoids changing stdout flags
                    // shared with the parent shell. O_WRONLY | O_NONBLOCK |
                    // O_NOCTTY | O_CLOEXEC use the host's constants.
                    let flags =
                        if OperatingSystem.IsMacOS() then
                            0x1 ||| 0x4 ||| 0x20000 ||| 0x1000000
                        else
                            0x1 ||| 0x800 ||| 0x100 ||| 0x80000

                    writer <- Libc.``open`` (Encoding.UTF8.GetString(path, 0, length), flags)

                    if writer < 0 then
                        raise (IOException "Cannot open cancellable terminal output.")

                if registration.IsNone then
                    registration <-
                        Some(PosixSignalRegistration.Create(PosixSignal.SIGWINCH, fun _ -> resized.Trigger()))

                if reader.IsNone then
                    reader <- Some(new TerminalReader(read)))

        member _.Stop() =
            lock gate (fun () ->
                reader |> Option.iter (fun active -> (active :> IDisposable).Dispose())
                reader <- None
                restore ()
                registration |> Option.iter _.Dispose()
                registration <- None

                if writer >= 0 then
                    Libc.close writer |> ignore
                    writer <- -1)

        member _.Read(cancellation) =
            lock gate (fun () ->
                match reader with
                | Some active -> active.Read cancellation
                | None -> invalidOp "Terminal input is not started.")

        member _.Write(text: string, cancellation) =
            if writer < 0 then
                invalidOp "Terminal output is not started."

            if text.Length > 0 then
                let maxBytes = Encoding.UTF8.GetMaxByteCount text.Length
                let rented = ArrayPool<byte>.Shared.Rent maxBytes

                try
                    let byteLen = Encoding.UTF8.GetBytes(text.AsSpan(), rented.AsSpan())
                    let pinned = GCHandle.Alloc(rented, GCHandleType.Pinned)
                    let descriptors = [| PollDescriptor(Descriptor = writer, Events = 4s) |]
                    let mutable offset = 0

                    try
                        while offset < byteLen do
                            cancellation.ThrowIfCancellationRequested()

                            let written =
                                Libc.write (
                                    writer,
                                    pinned.AddrOfPinnedObject() + nativeint offset,
                                    unativeint (min 32768 (byteLen - offset))
                                )

                            if written > 0n then
                                offset <- offset + int written
                            else
                                let error = Marshal.GetLastPInvokeError()

                                if written < 0n && error = 4 then
                                    ()
                                elif written < 0n && (error = 11 || error = 35) then
                                    descriptors[0].Returned <- 0s
                                    let ready = Libc.poll (descriptors, 1un, 25)

                                    if ready < 0 && Marshal.GetLastPInvokeError() <> 4 then
                                        raise (IOException "Cannot wait for terminal output.")
                                else
                                    raise (IOException $"Cannot write to the terminal (errno %d{error}).")
                    finally
                        pinned.Free()
                finally
                    ArrayPool<byte>.Shared.Return rented

        [<CLIEvent>]
        member _.Resized = resized.Publish

module TerminalDevice =
    /// The terminal of this process, or an error when it has none.
    let console () : Result<ITerminalDevice, string> =
        if Console.IsInputRedirected || Console.IsOutputRedirected then
            Error "An interactive terminal is required."
        elif UnixTerminalDevice.Available then
            Ok(UnixTerminalDevice() :> ITerminalDevice)
        else
            Error "Standard input and output are not a terminal."
