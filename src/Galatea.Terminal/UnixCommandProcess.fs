namespace Galatea.Terminal

open System
open System.Buffers
open System.Collections
open System.Collections.Generic
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandPollDescriptor =
    val mutable Descriptor: int
    val mutable Events: int16
    val mutable Returned: int16

module private CommandNative =
    [<Literal>]
    let O_RDONLY = 0

    [<Literal>]
    let O_NONBLOCK = 0x800

    [<Literal>]
    let O_CLOEXEC = 0x80000

    [<Literal>]
    let F_DUPFD_CLOEXEC = 1030

    [<Literal>]
    let F_GETFL = 3

    [<Literal>]
    let F_SETFL = 4

    [<Literal>]
    let POSIX_SPAWN_SETSID = 0x80s

    [<Literal>]
    let POSIX_SPAWN_SETSIGDEF = 0x04s

    [<Literal>]
    let POSIX_SPAWN_SETSIGMASK = 0x08s

    [<Literal>]
    let EINTR = 4

    [<Literal>]
    let ECHILD = 10

    [<Literal>]
    let EAGAIN = 11

    [<Literal>]
    let ESRCH = 3

    [<Literal>]
    let SIGKILL = 9

    [<DllImport("libc", EntryPoint = "gnu_get_libc_version")>]
    extern nativeint gnu_get_libc_version()

    [<DllImport("libc", SetLastError = true)>]
    extern int pipe2([<Out>] int[] descriptors, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int fcntl(int descriptor, int command, int argument)

    [<DllImport("libc")>]
    extern int posix_spawnattr_init(nativeint attributes)

    [<DllImport("libc")>]
    extern int posix_spawnattr_destroy(nativeint attributes)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setflags(nativeint attributes, int16 flags)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setsigdefault(nativeint attributes, nativeint signals)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setsigmask(nativeint attributes, nativeint signals)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_init(nativeint actions)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_destroy(nativeint actions)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_addclose(nativeint actions, int descriptor)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_addopen(
        nativeint actions,
        int descriptor,
        nativeint path,
        int flags,
        uint32 mode
    )

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_adddup2(nativeint actions, int descriptor, int destination)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_addchdir_np(nativeint actions, nativeint directory)

    [<DllImport("libc")>]
    extern int posix_spawn(
        int& pid,
        nativeint path,
        nativeint actions,
        nativeint attributes,
        nativeint[] argv,
        nativeint[] envp
    )

    [<DllImport("libc", SetLastError = true)>]
    extern int sigemptyset(nativeint signals)

    [<DllImport("libc", SetLastError = true)>]
    extern int sigaddset(nativeint signals, int signal)

    [<DllImport("libc", SetLastError = true)>]
    extern int waitid(int kind, uint32 pid, byte[] information, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int waitpid(int pid, int& status, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int kill(int pid, int signal)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int descriptor)

    [<DllImport("libc", SetLastError = true)>]
    extern int poll([<In; Out>] CommandPollDescriptor[] descriptors, unativeint count, int timeout)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int descriptor, [<Out>] byte[] buffer, unativeint count)

    let error operation (code: int) =
        IOException(operation + ": " + Win32Exception(code).Message)

    let check operation code =
        if code <> 0 then
            raise (error operation code)

    let checkSystem operation result =
        if result < 0 then
            raise (error operation (Marshal.GetLastPInvokeError()))

    let closeIfOpen descriptor =
        if descriptor >= 0 then
            close descriptor |> ignore

    // Pipes can occupy 0, 1 or 2 if a caller closed a standard descriptor.
    // Keep all pipe ends above them before installing the child file actions.
    let moveAboveStandard descriptor =
        if descriptor >= 3 then
            descriptor
        else
            let moved = fcntl (descriptor, F_DUPFD_CLOEXEC, 3)
            checkSystem "Cannot duplicate command pipe" moved
            close descriptor |> ignore
            moved

    let setNonblocking descriptor =
        let flags = fcntl (descriptor, F_GETFL, 0)
        checkSystem "Cannot inspect command pipe" flags

        fcntl (descriptor, F_SETFL, flags ||| O_NONBLOCK)
        |> checkSystem "Cannot configure command pipe"

type private CommandPipeReadStream(descriptor: int) =
    inherit Stream()

    let handle = new SafeFileHandle(nativeint descriptor, true)
    let mutable disposed = 0

    let readCore (buffer: Memory<byte>) (cancellation: CancellationToken) =
        if Volatile.Read(&disposed) <> 0 then
            raise (ObjectDisposedException(nameof CommandPipeReadStream))

        if buffer.Length = 0 then
            0
        else
            let count = min buffer.Length 65536
            let rented = ArrayPool<byte>.Shared.Rent(count)
            let mutable added = false

            try
                handle.DangerousAddRef(&added)
                let descriptor = int (handle.DangerousGetHandle())
                let polling = [| CommandPollDescriptor(Descriptor = descriptor, Events = 1s) |]
                let mutable result = None

                while result.IsNone do
                    cancellation.ThrowIfCancellationRequested()

                    if Volatile.Read(&disposed) <> 0 then
                        raise (ObjectDisposedException(nameof CommandPipeReadStream))

                    polling[0].Returned <- 0s
                    let ready = CommandNative.poll (polling, 1un, 50)

                    if ready < 0 then
                        let error = Marshal.GetLastPInvokeError()

                        if error <> CommandNative.EINTR then
                            raise (CommandNative.error "Cannot poll command output" error)
                    elif ready > 0 then
                        let received = CommandNative.read (descriptor, rented, unativeint count)

                        if received >= 0n then
                            let length = int received
                            rented.AsMemory(0, length).CopyTo buffer
                            result <- Some length
                        else
                            let error = Marshal.GetLastPInvokeError()

                            if error <> CommandNative.EINTR && error <> CommandNative.EAGAIN then
                                raise (CommandNative.error "Cannot read command output" error)

                result.Value
            finally
                if added then
                    handle.DangerousRelease()

                ArrayPool<byte>.Shared.Return(rented)

    override _.CanRead = Volatile.Read(&disposed) = 0
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength(_) = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

    override _.Read(buffer, offset, count) =
        readCore (buffer.AsMemory(offset, count)) CancellationToken.None

    override _.ReadAsync(buffer: byte[], offset, count, cancellation) =
        (Task.Run<int>(Func<int>(fun () -> readCore (buffer.AsMemory(offset, count)) cancellation), cancellation))

    override _.ReadAsync(buffer: Memory<byte>, cancellation) =
        ValueTask<int>(Task.Run<int>(Func<int>(fun () -> readCore buffer cancellation), cancellation))

    override this.Dispose(disposing) =
        if disposing && Interlocked.Exchange(&disposed, 1) = 0 then
            handle.Dispose()

        base.Dispose(disposing)

type private LinuxCommandProcess(pid: int, standardOutput: Stream, standardError: Stream) =
    let gate = obj ()
    let mutable exited = false
    let mutable disposed = false

    let exitTask: Task<int> =
        task {
            let information = Array.zeroCreate<byte> 128
            let mutable result = None

            while result.IsNone do
                let observed =
                    lock gate (fun () ->
                        Array.Clear information

                        // WNOWAIT reserves the leader PID until the whole
                        // session group has been killed, then waitpid reaps it.
                        let waited = CommandNative.waitid (1, uint32 pid, information, 0x01000005)

                        if waited < 0 then
                            let error = Marshal.GetLastPInvokeError()

                            if error = CommandNative.EINTR then
                                None
                            else
                                if error = CommandNative.ECHILD then
                                    exited <- true

                                raise (CommandNative.error "Cannot wait for command child" error)
                        elif BitConverter.ToInt32(information, 16) <> pid then
                            None
                        else
                            let stopped = CommandNative.kill (-pid, CommandNative.SIGKILL)
                            let stopError = Marshal.GetLastPInvokeError()
                            let mutable status = 0
                            let mutable reaped = -1
                            let mutable interrupted = true

                            while interrupted do
                                reaped <- CommandNative.waitpid (pid, &status, 0)
                                interrupted <- reaped < 0 && Marshal.GetLastPInvokeError() = CommandNative.EINTR

                            exited <- true

                            if reaped <> pid then
                                raise (CommandNative.error "Cannot reap command child" (Marshal.GetLastPInvokeError()))

                            if stopped < 0 && stopError <> CommandNative.ESRCH then
                                raise (CommandNative.error "Cannot stop command child group" stopError)

                            if status &&& 0x7f = 0 then
                                Some((status >>> 8) &&& 0xff)
                            else
                                Some(128 + (status &&& 0x7f)))

                match observed with
                | Some code -> result <- Some code
                | None -> do! Task.Delay 25

            return result.Value
        }

    interface ICommandProcess with
        member _.StandardOutput = standardOutput
        member _.StandardError = standardError
        member _.WaitForExitAsync(cancellation) = exitTask.WaitAsync cancellation

        member _.Stop() =
            lock gate (fun () ->
                if not exited then
                    let signaled = CommandNative.kill (-pid, CommandNative.SIGKILL)

                    if signaled < 0 && Marshal.GetLastPInvokeError() <> CommandNative.ESRCH then
                        raise (CommandNative.error "Cannot stop command child group" (Marshal.GetLastPInvokeError())))

        member this.Dispose() =
            let shouldDispose =
                lock gate (fun () ->
                    if disposed then
                        false
                    else
                        disposed <- true
                        true)

            if shouldDispose then
                try
                    (this :> ICommandProcess).Stop()
                finally
                    standardOutput.Dispose()
                    standardError.Dispose()

/// Starts a detached command with closed stdin and separate output pipes.
module UnixCommandProcess =
    let private supported () =
        if not (OperatingSystem.IsLinux()) then
            raise (PlatformNotSupportedException "The Unix command host currently supports Linux glibc only.")

        if
            RuntimeInformation.ProcessArchitecture <> Architecture.X64
            && RuntimeInformation.ProcessArchitecture <> Architecture.Arm64
        then
            raise (PlatformNotSupportedException "The Unix command host requires 64-bit Linux.")

        let version =
            try
                CommandNative.gnu_get_libc_version () |> Marshal.PtrToStringAnsi
            with :? EntryPointNotFoundException ->
                raise (PlatformNotSupportedException "The Unix command host requires glibc.")

        let parsed =
            match Version.TryParse version with
            | true, value -> value
            | _ -> raise (PlatformNotSupportedException "Cannot identify the glibc version for command support.")

        if parsed < Version(2, 29) then
            raise (PlatformNotSupportedException "The Unix command host requires glibc 2.29 or newer.")

    let Start (command: string, directory: string) : ICommandProcess =
        supported ()

        if String.IsNullOrWhiteSpace command || command.Contains '\u0000' then
            invalidArg (nameof command) "Provide a non-empty command without NUL characters."

        if
            String.IsNullOrWhiteSpace directory
            || directory.Contains '\u0000'
            || not (Path.IsPathFullyQualified directory)
        then
            invalidArg (nameof directory) "Choose an absolute local directory."

        if not (Directory.Exists directory) then
            raise (DirectoryNotFoundException("The command working directory does not exist: " + directory))

        let shell =
            Environment.GetEnvironmentVariable "SHELL"
            |> Option.ofObj
            |> Option.filter (fun path -> Path.IsPathFullyQualified path && File.Exists path)
            |> Option.defaultValue "/bin/sh"

        let unmanagedStrings = ResizeArray<nativeint>()

        let nativeString (value: string) =
            let pointer = Marshal.StringToCoTaskMemUTF8 value
            unmanagedStrings.Add pointer
            pointer

        let mutable stdoutRead = -1
        let mutable stdoutWrite = -1
        let mutable stderrRead = -1
        let mutable stderrWrite = -1
        let mutable attributes = 0n
        let mutable actions = 0n
        let mutable signalSet = 0n
        let mutable attributesReady = false
        let mutable actionsReady = false
        let mutable spawned = 0
        let mutable ownedOutput: Stream option = None
        let mutable ownedError: Stream option = None

        let cleanup () =
            if actionsReady then
                CommandNative.posix_spawn_file_actions_destroy actions |> ignore
                actionsReady <- false

            if attributesReady then
                CommandNative.posix_spawnattr_destroy attributes |> ignore
                attributesReady <- false

            if signalSet <> 0n then
                Marshal.FreeHGlobal signalSet

            if actions <> 0n then
                Marshal.FreeHGlobal actions

            if attributes <> 0n then
                Marshal.FreeHGlobal attributes

            for pointer in unmanagedStrings do
                Marshal.FreeCoTaskMem pointer

            CommandNative.closeIfOpen stdoutRead
            CommandNative.closeIfOpen stdoutWrite
            CommandNative.closeIfOpen stderrRead
            CommandNative.closeIfOpen stderrWrite
            stdoutRead <- -1
            stdoutWrite <- -1
            stderrRead <- -1
            stderrWrite <- -1

        try
            let stdoutPipe = Array.zeroCreate<int> 2

            CommandNative.pipe2 (stdoutPipe, CommandNative.O_CLOEXEC)
            |> CommandNative.checkSystem "Cannot open command stdout pipe"

            stdoutRead <- stdoutPipe[0]
            stdoutWrite <- stdoutPipe[1]
            stdoutRead <- CommandNative.moveAboveStandard stdoutRead
            stdoutWrite <- CommandNative.moveAboveStandard stdoutWrite

            let stderrPipe = Array.zeroCreate<int> 2

            CommandNative.pipe2 (stderrPipe, CommandNative.O_CLOEXEC)
            |> CommandNative.checkSystem "Cannot open command stderr pipe"

            stderrRead <- stderrPipe[0]
            stderrWrite <- stderrPipe[1]
            stderrRead <- CommandNative.moveAboveStandard stderrRead
            stderrWrite <- CommandNative.moveAboveStandard stderrWrite
            CommandNative.setNonblocking stdoutRead
            CommandNative.setNonblocking stderrRead

            let nullPointer = nativeString "/dev/null"
            let directoryPointer = nativeString directory
            let shellPointer = nativeString shell
            let dashC = nativeString "-c"
            let commandPointer = nativeString command

            // glibc owns these opaque structs. Reserve aligned excess storage
            // and let libc initialize and destroy their internal allocations.
            attributes <- Marshal.AllocHGlobal 1024
            actions <- Marshal.AllocHGlobal 256
            signalSet <- Marshal.AllocHGlobal 128

            CommandNative.posix_spawnattr_init attributes
            |> CommandNative.check "Cannot initialize spawn attributes"

            attributesReady <- true

            CommandNative.posix_spawn_file_actions_init actions
            |> CommandNative.check "Cannot initialize spawn actions"

            actionsReady <- true

            CommandNative.sigemptyset signalSet
            |> CommandNative.checkSystem "Cannot clear child signal set"

            for signal in [ 2; 3; 13; 15; 20 ] do
                CommandNative.sigaddset (signalSet, signal)
                |> CommandNative.checkSystem "Cannot reset child signal"

            CommandNative.posix_spawnattr_setsigdefault (attributes, signalSet)
            |> CommandNative.check "Cannot set child signal defaults"

            CommandNative.sigemptyset signalSet
            |> CommandNative.checkSystem "Cannot clear child signal mask"

            CommandNative.posix_spawnattr_setsigmask (attributes, signalSet)
            |> CommandNative.check "Cannot set child signal mask"

            CommandNative.posix_spawnattr_setflags (
                attributes,
                CommandNative.POSIX_SPAWN_SETSID
                ||| CommandNative.POSIX_SPAWN_SETSIGDEF
                ||| CommandNative.POSIX_SPAWN_SETSIGMASK
            )
            |> CommandNative.check "Cannot create a detached command session"

            for descriptor in [ stdoutRead; stderrRead ] do
                CommandNative.posix_spawn_file_actions_addclose (actions, descriptor)
                |> CommandNative.check "Cannot close child pipe read end"

            CommandNative.posix_spawn_file_actions_addopen (actions, 0, nullPointer, CommandNative.O_RDONLY, 0u)
            |> CommandNative.check "Cannot close child stdin"

            CommandNative.posix_spawn_file_actions_adddup2 (actions, stdoutWrite, 1)
            |> CommandNative.check "Cannot attach child stdout"

            CommandNative.posix_spawn_file_actions_adddup2 (actions, stderrWrite, 2)
            |> CommandNative.check "Cannot attach child stderr"

            for descriptor in [ stdoutWrite; stderrWrite ] do
                CommandNative.posix_spawn_file_actions_addclose (actions, descriptor)
                |> CommandNative.check "Cannot close duplicate child pipe end"

            CommandNative.posix_spawn_file_actions_addchdir_np (actions, directoryPointer)
            |> CommandNative.check "Cannot set child directory"

            let environment = Dictionary<string, string>(StringComparer.Ordinal)

            for entry in Environment.GetEnvironmentVariables() |> Seq.cast<DictionaryEntry> do
                environment[string entry.Key] <- string entry.Value

            environment["PWD"] <- directory

            let argv = [| shellPointer; dashC; commandPointer; 0n |]

            let envp =
                environment
                |> Seq.map (fun pair -> nativeString (pair.Key + "=" + pair.Value))
                |> Seq.toArray
                |> fun values -> Array.append values [| 0n |]

            CommandNative.posix_spawn (&spawned, shellPointer, actions, attributes, argv, envp)
            |> CommandNative.check "Cannot start command child"

            let output = new CommandPipeReadStream(stdoutRead) :> Stream
            stdoutRead <- -1
            ownedOutput <- Some output
            let errors = new CommandPipeReadStream(stderrRead) :> Stream
            stderrRead <- -1
            ownedError <- Some errors
            let child = new LinuxCommandProcess(spawned, output, errors) :> ICommandProcess
            ownedOutput <- None
            ownedError <- None
            cleanup ()
            child
        with error ->
            if spawned > 0 then
                CommandNative.kill (-spawned, CommandNative.SIGKILL) |> ignore
                let mutable status = 0
                let mutable interrupted = true

                while interrupted do
                    let reaped = CommandNative.waitpid (spawned, &status, 0)
                    interrupted <- reaped < 0 && Marshal.GetLastPInvokeError() = CommandNative.EINTR

            ownedOutput |> Option.iter (fun stream -> stream.Dispose())
            ownedError |> Option.iter (fun stream -> stream.Dispose())
            cleanup ()
            raise error
