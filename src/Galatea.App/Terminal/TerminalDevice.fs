namespace Galatea.Terminal

open System
open System.Buffers
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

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
    let buffer = Array.zeroCreate<byte> 8192

    let sizeRequest =
        if OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() then
            0x40087468un
        else
            0x5413un

    let restore () =
        lock gate (fun () ->
            if raw then
                Libc.tcsetattr (input, 0, original) |> ignore
                raw <- false)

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
                        elif OperatingSystem.IsFreeBSD() then
                            0x1 ||| 0x4 ||| 0x8000 ||| 0x100000
                        else
                            0x1 ||| 0x800 ||| 0x100 ||| 0x80000

                    writer <- Libc.``open`` (Encoding.UTF8.GetString(path, 0, length), flags)

                    if writer < 0 then
                        raise (IOException "Cannot open cancellable terminal output.")

                if registration.IsNone then
                    registration <-
                        Some(PosixSignalRegistration.Create(PosixSignal.SIGWINCH, fun _ -> resized.Trigger())))

        member _.Stop() =
            restore ()

            lock gate (fun () ->
                registration |> Option.iter _.Dispose()
                registration <- None

                if writer >= 0 then
                    Libc.close writer |> ignore
                    writer <- -1)

        member _.Read(cancellation) =
            Task.Run<byte array>(
                (fun () ->
                    let descriptors = [| PollDescriptor(Descriptor = input, Events = 1s) |]
                    let mutable result: byte array option = None

                    // Poll briefly so cancellation, such as a terminal handoff, stops reading.
                    while result.IsNone do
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
                            elif Marshal.GetLastPInvokeError() <> 4 && Marshal.GetLastPInvokeError() <> 11 then
                                raise (IOException "Cannot read from the terminal.")

                    result.Value),
                cancellation
            )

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

module internal Kernel32 =
    [<DllImport("kernel32", SetLastError = true)>]
    extern SafeWaitHandle OpenThread(uint32 access, bool inheritHandle, uint32 threadId)

    [<DllImport("kernel32")>]
    extern uint32 GetCurrentThreadId()

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool CancelSynchronousIo(SafeWaitHandle thread)

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool WriteFile(nativeint handle, nativeint buffer, uint32 count, uint32& written, nativeint overlapped)

    [<DllImport("kernel32", SetLastError = true)>]
    extern nativeint GetStdHandle(int handle)

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool GetConsoleMode(nativeint handle, uint32& mode)

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool SetConsoleMode(nativeint handle, uint32 mode)

    [<DllImport("kernel32", SetLastError = true)>]
    extern uint32 WaitForSingleObject(nativeint handle, uint32 milliseconds)

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool ReadFile(nativeint handle, byte[] buffer, uint32 count, uint32& read, nativeint overlapped)

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool SetConsoleCP(uint32 page)

    [<DllImport("kernel32", SetLastError = true)>]
    extern bool SetConsoleOutputCP(uint32 page)

    [<DllImport("kernel32", SetLastError = true)>]
    extern uint32 GetConsoleCP()

    [<DllImport("kernel32", SetLastError = true)>]
    extern uint32 GetConsoleOutputCP()

/// A Windows console in virtual-terminal input and output mode. The console
/// then reports keys and the pointer as the same escape sequences as Unix
/// terminals, decoded by `InputDecoder`.
type WindowsTerminalDevice() =
    let resized = Event<unit>()
    let input = Kernel32.GetStdHandle -10
    let output = Kernel32.GetStdHandle -11
    let mutable inputMode = 0u
    let mutable outputMode = 0u
    let mutable inputCodePage = 0u
    let mutable outputCodePage = 0u
    let mutable started = false
    let mutable lastSize = struct (0, 0)
    let buffer = Array.zeroCreate<byte> 8192

    let size () =
        try
            struct (max 1 Console.WindowWidth, max 1 Console.WindowHeight)
        // Console.WindowWidth throws IOException or PlatformNotSupportedException without a console window.
        with
        | :? IOException
        | :? PlatformNotSupportedException -> struct (80, 24)

    interface ITerminalDevice with
        member _.Size = size ()

        member _.Start() =
            if not started then
                if
                    not (Kernel32.GetConsoleMode(input, &inputMode))
                    || not (Kernel32.GetConsoleMode(output, &outputMode))
                then
                    raise (IOException "Cannot read Windows console modes.")

                inputCodePage <- Kernel32.GetConsoleCP()
                outputCodePage <- Kernel32.GetConsoleOutputCP()

                if inputCodePage = 0u || outputCodePage = 0u then
                    raise (IOException "Cannot read Windows console code pages.")

                // The host calls Stop even if a later setup step fails.
                started <- true

                if not (Kernel32.SetConsoleCP 65001u) || not (Kernel32.SetConsoleOutputCP 65001u) then
                    raise (IOException "Cannot enter UTF-8 console mode.")

                // Virtual-terminal input without line editing, echo, or Ctrl+C processing.
                if
                    not (Kernel32.SetConsoleMode(input, (inputMode &&& ~~~0x7u) ||| 0x200u))
                    || not (Kernel32.SetConsoleMode(output, outputMode ||| 0x4u ||| 0x8u))
                then
                    raise (IOException "Cannot enter virtual-terminal console mode.")

                lastSize <- size ()

        member _.Stop() =
            if started then
                Kernel32.SetConsoleMode(input, inputMode) |> ignore
                Kernel32.SetConsoleMode(output, outputMode) |> ignore
                Kernel32.SetConsoleCP(inputCodePage) |> ignore
                Kernel32.SetConsoleOutputCP(outputCodePage) |> ignore
                started <- false

        member _.Read(cancellation) =
            Task.Run<byte array>(
                (fun () ->
                    let mutable result: byte array option = None

                    while result.IsNone do
                        cancellation.ThrowIfCancellationRequested()

                        // The console reports window changes as records ReadFile skips; poll the size.
                        let current = size ()

                        if current <> lastSize then
                            lastSize <- current
                            resized.Trigger()

                        match Kernel32.WaitForSingleObject(input, 50u) with
                        | 0u ->
                            let mutable count = 0u

                            if Kernel32.ReadFile(input, buffer, uint32 buffer.Length, &count, 0n) then
                                if count > 0u then
                                    result <- Some(Array.sub buffer 0 (int count))
                            else
                                raise (IOException "Cannot read from the Windows console.")
                        | 0xffffffffu -> raise (IOException "Cannot wait for Windows console input.")
                        | _ -> ()

                    result.Value),
                cancellation
            )

        member _.Write(text: string, cancellation) =
            if text.Length > 0 then
                use thread = Kernel32.OpenThread(1u, false, Kernel32.GetCurrentThreadId())

                if thread.IsInvalid then
                    raise (IOException "Cannot open the terminal writer thread.")
                // Retry cancellation across the gap between checking the token and
                // entering WriteFile. Stop callbacks before this thread can write again.
                use timer =
                    new Timer(
                        (fun _ -> Kernel32.CancelSynchronousIo thread |> ignore),
                        null,
                        Timeout.Infinite,
                        Timeout.Infinite
                    )

                let maxBytes = Encoding.UTF8.GetMaxByteCount text.Length
                let rented = ArrayPool<byte>.Shared.Rent(max 1 maxBytes)

                try
                    let byteLen = Encoding.UTF8.GetBytes(text.AsSpan(), rented.AsSpan())
                    let pinned = GCHandle.Alloc(rented, GCHandleType.Pinned)
                    let registration = cancellation.Register(fun () -> timer.Change(0, 10) |> ignore)
                    let mutable offset = 0

                    try
                        while offset < byteLen do
                            cancellation.ThrowIfCancellationRequested()
                            let mutable written = 0u

                            if
                                not (
                                    Kernel32.WriteFile(
                                        output,
                                        pinned.AddrOfPinnedObject() + nativeint offset,
                                        uint32 (min 16384 (byteLen - offset)),
                                        &written,
                                        0n
                                    )
                                )
                            then
                                let error = Marshal.GetLastPInvokeError()
                                cancellation.ThrowIfCancellationRequested()
                                raise (IOException $"Cannot write to the Windows console (error %d{error}).")

                            if written = 0u then
                                raise (IOException "Windows console output made no progress.")

                            offset <- offset + int written
                    finally
                        registration.Dispose()
                        timer.DisposeAsync().AsTask().GetAwaiter().GetResult()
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
        elif OperatingSystem.IsWindows() then
            Ok(WindowsTerminalDevice() :> ITerminalDevice)
        elif UnixTerminalDevice.Available then
            Ok(UnixTerminalDevice() :> ITerminalDevice)
        else
            Error "Standard input and output are not a terminal."
