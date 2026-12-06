module Galatea.Terminal.TerminalDeviceTests

open System
open System.Diagnostics
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Tests
open Galatea.TestSupport

[<DllImport("libc", EntryPoint = "fcntl", SetLastError = true)>]
extern int private fcntlGet(int descriptor, int command)

[<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
extern int private ioctlSetSize(int descriptor, unativeint request, byte[] size)

// Apple ARM64 passes the first variadic argument on the stack after x0–x7.
[<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
extern int private ioctlSetSizeAppleArm64(
    int descriptor,
    unativeint request,
    nativeint x2,
    nativeint x3,
    nativeint x4,
    nativeint x5,
    nativeint x6,
    nativeint x7,
    byte[] size
)

[<DllImport("libc", SetLastError = true)>]
extern int private dup2(int source, int target)

type private InputPipe() =
    let descriptors = Array.zeroCreate<int> 2
    let mutable closed = false

    do
        Expect.equal (Libc.pipe descriptors) 0 "create a real Unix input pipe"
        UnixPty.setPairCloseOnExec descriptors[0] descriptors[1]

    member _.Input = descriptors[0]

    member _.Write text =
        let bytes = Encoding.UTF8.GetBytes(text: string)

        Expect.equal
            (UnixPty.retryInterrupted (fun () -> Libc.writeBytes (descriptors[1], bytes, unativeint bytes.Length)))
            (nativeint bytes.Length)
            "write input"

    member _.CloseOutput() =
        if not closed then
            closed <- true
            Libc.close descriptors[1] |> ignore

    interface IDisposable with
        member this.Dispose() =
            this.CloseOutput()
            Libc.close descriptors[0] |> ignore

let private cancelled (pending: Task<byte array>) =
    throwsTask<OperationCanceledException>
        (fun () ->
            task {
                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 2.)
                return ()
            })
        "a cancelled read wakes without input"

let private termios fd =
    let settings = Array.zeroCreate<byte> 256
    Expect.equal (Libc.tcgetattr (fd, settings)) 0 "read PTY settings"
    settings

let private canonical (settings: byte array) =
    if OperatingSystem.IsMacOS() then
        BitConverter.ToUInt64(settings, 24) &&& 0x100UL <> 0UL
    else
        BitConverter.ToUInt32(settings, 12) &&& 0x2u <> 0u

let runPtyProbe () =
    task {
        use terminal = new UnixTerminalDevice()
        let device = terminal :> ITerminalDevice

        let resized =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        use _subscription =
            device.Resized.Subscribe(fun () -> resized.TrySetResult() |> ignore)

        Expect.equal device.Size (struct (113, 47)) "initial PTY size"
        device.Start()
        let pending = device.Read CancellationToken.None
        device.Write("R", CancellationToken.None)

        do! resized.Task.WaitAsync(TimeSpan.FromSeconds 5.)
        Expect.equal device.Size (struct (97, 35)) "PTY size after SIGWINCH"

        let! bytes = pending.WaitAsync(TimeSpan.FromSeconds 5.)
        Expect.equal bytes [| byte 'x' |] "raw input arrives without a newline"

        use cancellation = new CancellationTokenSource()
        let pending = device.Read cancellation.Token
        cancellation.Cancel()
        do! cancelled pending
        device.Stop()

        // Both standard descriptors refer to the same slave in this isolated probe.
        device.Start()
        use pipe = new InputPipe()
        Expect.equal (dup2 (pipe.Input, 0)) 0 "temporarily replace stdin with a pipe"

        try
            Expect.throwsT<IO.IOException> device.Stop "tcsetattr on the pipe must report failure"
        finally
            Expect.equal (dup2 (1, 0)) 0 "reattach the still-raw PTY"

        device.Start()
        device.Stop()

        let stopped =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        device.Start()
        let pending = device.Read CancellationToken.None

        use _stopFromResize =
            device.Resized.Subscribe(fun () ->
                device.Stop()
                stopped.TrySetResult() |> ignore)

        Expect.equal (UnixPty.kill (Environment.ProcessId, 28)) 0 "send SIGWINCH to stop from the resize callback"
        do! stopped.Task.WaitAsync(TimeSpan.FromSeconds 5.)
        do! cancelled pending
        Expect.isTrue (canonical (termios 0)) "the resize callback restored canonical mode"

        // Leave this device started so only ProcessExit can restore its modes.
        let exitDevice = new UnixTerminalDevice() :> ITerminalDevice
        exitDevice.Start()
        Expect.isFalse (canonical (termios 0)) "the subprocess leaves raw mode active before exit"
    }

let private maskPendin (settings: byte array) =
    // Darwin can set PENDIN when returning to canonical mode.
    if OperatingSystem.IsMacOS() then
        let flags = BitConverter.ToUInt64(settings, 24) &&& ~~~0x20000000UL
        BitConverter.GetBytes(flags).CopyTo(settings, 24)
    else
        let flags = BitConverter.ToUInt32(settings, 12) &&& ~~~0x4000u
        BitConverter.GetBytes(flags).CopyTo(settings, 12)

let private resize slave (rows: uint16) columns pixelWidth pixelHeight =
    let size =
        [| rows; columns; pixelWidth; pixelHeight |]
        |> Array.collect BitConverter.GetBytes

    let request = if OperatingSystem.IsMacOS() then 0x80087467un else 0x5414un

    let result =
        if
            OperatingSystem.IsMacOS()
            && RuntimeInformation.ProcessArchitecture = Architecture.Arm64
        then
            ioctlSetSizeAppleArm64 (slave, request, 0n, 0n, 0n, 0n, 0n, 0n, size)
        else
            ioctlSetSize (slave, request, size)

    Expect.equal result 0 "set PTY window size"

let private waitReady master =
    let descriptors = [| PollDescriptor(Descriptor = master, Events = 1s) |]
    let timer = Stopwatch.StartNew()

    let rec poll () =
        let remaining = 12000L - timer.ElapsedMilliseconds

        if remaining <= 0L then
            failtest "terminal probe did not become ready"

        let result = Libc.poll (descriptors, int remaining)

        if result < 0 && Marshal.GetLastPInvokeError() = 4 then
            poll ()
        else
            Expect.equal result 1 "terminal probe became ready"

    poll ()
    let marker = Array.zeroCreate<byte> 1
    Expect.equal (UnixPty.retryInterrupted (fun () -> Libc.read (master, marker, 1un))) 1n "read terminal probe marker"
    Expect.equal marker [| byte 'R' |] "expected terminal probe output"

let rec private waitChild pid options =
    let mutable status = 0

    match UnixPty.waitpid (pid, &status, options) with
    | -1 when Marshal.GetLastPInvokeError() = 4 -> waitChild pid options
    | 0 -> None
    | child when child = pid -> Some status
    | _ ->
        let error = Marshal.GetLastPInvokeError()
        failtestf "waitpid failed (errno %d)" error

let private verifyPty () =
    task {
        let master, slave = UnixPty.openPty ()

        try
            let original = termios slave
            Expect.isTrue (canonical original) "expected canonical input before Start"
            resize slave 47us 113us 1234us 5678us
            let command = UnixPty.testCommand [ "--terminal-device-probe" ]

            let pid =
                UnixPty.spawn master slave [ 0; 1 ] None false command (UnixPty.environment ())

            let mutable status = None

            try
                do! Task.Run(fun () -> waitReady master)
                Expect.isFalse (canonical (termios slave)) "Start must enable raw input"
                resize slave 35us 97us 0us 0us
                Expect.equal (UnixPty.kill (pid, 28)) 0 "send SIGWINCH"

                Expect.equal
                    (UnixPty.retryInterrupted (fun () -> Libc.writeBytes (master, [| byte 'x' |], 1un)))
                    1n
                    "send raw input"

                let timer = Stopwatch.StartNew()

                while status.IsNone do
                    status <- waitChild pid 1 // WNOHANG

                    if status.IsNone then
                        if timer.Elapsed >= TimeSpan.FromSeconds 10. then
                            failtest "terminal probe did not exit within 10 seconds"

                        do! Task.Delay 10

                Expect.equal (status.Value &&& 0x7f) 0 "probe exited normally"
                Expect.equal ((status.Value >>> 8) &&& 0xff) 0 "probe exited successfully"
                let restored = termios slave
                maskPendin original
                maskPendin restored
                Expect.equal restored original "ProcessExit restored all terminal settings"
            finally
                if status.IsNone then
                    UnixPty.kill (pid, 9) |> ignore
                    waitChild pid 0 |> ignore
        finally
            Libc.close slave |> ignore
            Libc.close master |> ignore
    }

let tests =
    testList
        "terminal device.integration"
        [
            testCase "wake pipe descriptors are nonblocking and close on exec"
            <| fun () ->
                use pipe = new WakePipe()
                let nonblocking = if OperatingSystem.IsMacOS() then 0x4 else 0x800

                for descriptor in [ pipe.Descriptor; pipe.WriteDescriptor ] do
                    let descriptorFlags = fcntlGet (descriptor, 1) // F_GETFD
                    let statusFlags = fcntlGet (descriptor, 3) // F_GETFL
                    Expect.isGreaterThanOrEqual descriptorFlags 0 "read descriptor flags"
                    Expect.isGreaterThanOrEqual statusFlags 0 "read file status flags"
                    Expect.equal (descriptorFlags &&& 1) 1 "FD_CLOEXEC is set"
                    Expect.equal (statusFlags &&& nonblocking) nonblocking "O_NONBLOCK is set"
            testCaseTask "a real PTY preserves input, reentrant stops and exit restoration"
            <| verifyPty
            testCaseTask "wake pulses preserve a pending read and input arrives immediately"
            <| fun () ->
                task {
                    use input = new InputPipe()
                    use reader = new TerminalReader(input.Input)
                    let pending = reader.Read CancellationToken.None

                    for _ in 1..10000 do
                        reader.Wake()

                    do! Task.Delay 80
                    Expect.isFalse pending.IsCompleted "resize wakeups are not EOF or synthetic input"
                    input.Write "界👩‍💻"
                    let! bytes = pending.WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.equal (Encoding.UTF8.GetString bytes) "界👩‍💻" "input is unchanged"
                }
            testCaseTask "cancelling idle input allows a later read"
            <| fun () ->
                task {
                    use input = new InputPipe()
                    use reader = new TerminalReader(input.Input)
                    use cancellation = new CancellationTokenSource()
                    let pending = reader.Read cancellation.Token
                    do! Task.Delay 80
                    cancellation.Cancel()
                    do! cancelled pending
                    let next = reader.Read CancellationToken.None
                    input.Write "next"
                    let! bytes = next.WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.equal (Encoding.UTF8.GetString bytes) "next" "cancelled reads do not steal later input"
                }
            testCaseTask "shutdown joins an idle native read and is idempotent"
            <| fun () ->
                task {
                    use input = new InputPipe()
                    use reader = new TerminalReader(input.Input)
                    let pending = reader.Read CancellationToken.None
                    do! Task.Delay 80
                    do! Task.Run(Action(fun () -> (reader :> IDisposable).Dispose())).WaitAsync(TimeSpan.FromSeconds 2.)
                    do! cancelled pending
                    (reader :> IDisposable).Dispose()
                }
            testCaseTask "already cancelled reads leave waiting input untouched"
            <| fun () ->
                task {
                    use input = new InputPipe()
                    use reader = new TerminalReader(input.Input)
                    input.Write "retained"
                    do! cancelled (reader.Read(CancellationToken(true)))
                    let! bytes = (reader.Read CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.equal (Encoding.UTF8.GetString bytes) "retained" "cancellation wins before consuming input"
                }
            testCaseTask "closing the input descriptor's peer reports EOF"
            <| fun () ->
                task {
                    use input = new InputPipe()
                    use reader = new TerminalReader(input.Input)
                    let pending = reader.Read CancellationToken.None
                    input.CloseOutput()
                    let! bytes = pending.WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.isEmpty bytes "real EOF completes the read"
                }
            testCase "a disposed device cannot restart"
            <| fun () ->
                use device = new UnixTerminalDevice()
                (device :> IDisposable).Dispose()

                Expect.throwsT<ObjectDisposedException>
                    (fun () -> (device :> ITerminalDevice).Start())
                    "dispose ends ownership"
        ]
