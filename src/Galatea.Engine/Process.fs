namespace Galatea.Engine

open System
open System.Threading
open System.Threading.Tasks

type ExecRequest =
    {
        cmd: string
        cwd: string
        waitMs: int
        pty: bool
        background: bool
        stallTimeoutMs: int option
        env: Map<string, string>
        logDir: string
    }

[<RequireQualifiedAccess>]
type ProcessStatus =
    | Running
    | Stalled
    | Exited of exitCode: int

type ProcessReply =
    {
        procId: string
        status: ProcessStatus
        output: string
        truncated: bool
        logPath: string
    }

type ProcessSummary =
    {
        procId: string
        launchCommand: string
    }

[<RequireQualifiedAccess>]
type ProcessChange =
    | Started of ProcessSummary
    | Stopped of procId: string

type ProcessContext =
    {
        confined: bool
        launchCommand: string
        cwd: string
        recentStdin: string
        recentOutput: string
    }

type DirectRequest =
    {
        command: string
        args: string list
        cwd: string
        env: Map<string, string>
        stdin: byte[]
        timeoutMs: int
        maxOutputBytes: int
    }

type DirectResult =
    {
        exitCode: int
        stdout: byte[]
        stderr: byte[]
        truncated: bool
    }

open System.Collections.Concurrent
open System.Threading.Channels
open System.Collections.Generic
open System.ComponentModel
open System.IO
open System.IO.Pipelines
open System.Runtime.InteropServices
open System.Text
open Galatea

module internal Spawn =
    [<DllImport("galatea_spawn")>]
    extern int galatea_spawn(
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string exe,
        nativeint[] argv,
        nativeint[] envp,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string cwd,
        int mode,
        int pdeathsig,
        [<Out>] int[] fds
    )

    [<DllImport("galatea_spawn")>]
    extern int galatea_waitpid(int pid, int block, int& exitCode)

    [<DllImport("libc")>]
    extern int access([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int mode)

    [<DllImport("libc")>]
    extern int kill(int pid, int signal)

    [<DllImport("libc")>]
    extern int close(int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int fd, byte[] buffer, unativeint size)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint write(int fd, byte& buffer, unativeint size)

    let private withVector (items: string list) action =
        let vec = Array.zeroCreate<nativeint>(items.Length + 1)

        try
            items |> List.iteri (fun i item -> vec[i] <- Marshal.StringToCoTaskMemUTF8 item)
            action vec
        finally
            for p in vec do
                Marshal.FreeCoTaskMem p

    let invoke exe args vars cwd mode pdeathsig =
        let fds = Array.zeroCreate 3

        let spawn argv envp =
            galatea_spawn (exe, argv, envp, cwd, mode, pdeathsig, fds)

        let pid = withVector args (fun argv -> withVector vars (spawn argv))
        pid, fds

    module PollReactor =
        [<Struct; StructLayout(LayoutKind.Sequential)>]
        type Descriptor =
            val mutable fd: int
            val mutable events: int16
            val mutable returned: int16

        [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
        extern int private pollLinux([<In; Out>] Descriptor[] fds, unativeint count, int timeout)

        [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
        extern int private pollDarwin([<In; Out>] Descriptor[] fds, uint32 count, int timeout)

        [<DllImport("libc", SetLastError = true)>]
        extern int private pipe2([<Out>] int[] fds, int flags)

        [<DllImport("libc", SetLastError = true)>]
        extern int private pipe([<Out>] int[] fds)

        [<DllImport("libc", SetLastError = true)>]
        extern int private fcntl(int fd, int cmd, int arg)

        // Darwin arm64 passes the variadic argument on the stack after x0..x7.
        [<DllImport("libc", EntryPoint = "fcntl", SetLastError = true)>]
        extern int private fcntlArm(int fd, int cmd, int a, int b, int c, int d, int e, int f, nativeint arg)

        let private wakePipe () =
            let fds = Array.zeroCreate 2

            let check rc =
                if rc < 0 then
                    UnixFileStatus.failIo "reactor pipe" (Marshal.GetLastPInvokeError())

            if OperatingSystem.IsMacOS() then
                check (pipe fds)

                try
                    for fd in fds do
                        let set cmd arg =
                            if RuntimeInformation.ProcessArchitecture = Architecture.Arm64 then
                                check (fcntlArm (fd, cmd, 0, 0, 0, 0, 0, 0, nativeint arg))
                            else
                                check (fcntl (fd, cmd, arg))

                        set 2 1 // F_SETFD, FD_CLOEXEC
                        set 4 4 // F_SETFL, O_NONBLOCK
                with _ ->
                    Array.iter (close >> ignore) fds
                    reraise ()
            else
                let flags = UnixFileStatus.openFlags ()
                check (pipe2 (fds, flags.nonBlock ||| flags.closeOnExec))

            fds

        // A descendant can hold both pipes open after the leader exits. Watch the
        // leader too, without reaping it or releasing WNOWAIT's process-group protection.
        [<DllImport("libc", EntryPoint = "syscall")>]
        extern nativeint private pidfdOpen(nativeint number, int pid, uint32 flags)

        let exitFd pid =
            if OperatingSystem.IsLinux() then
                int (pidfdOpen (434n, pid, 0u))
            else
                -1

        [<Struct; NoEquality; NoComparison>]
        type private Watch =
            {
                first: int
                second: int
                leader: int
                events: int16
                deadline: int64
                generation: int64
                ready: TaskCompletionSource
            }

        [<NoEquality; NoComparison>]
        type Shard =
            private
                {
                    incoming: ConcurrentQueue<Watch>
                    pipe: int[]
                }

        let mutable private exits = 0L

        let private wake shard =
            let mutable b = 1uy
            // EAGAIN means a wakeup is already queued.
            while write (shard.pipe[1], &b, 1un) < 0n && Marshal.GetLastPInvokeError() = 4 do
                ()

        // A live timer or SIGCHLD watch may own no descriptors at all.
        let tryPack (add: int -> int16 -> unit) (ready: Task) first second leader events =
            if ready.IsCompleted then
                false
            else
                if first >= 0 then
                    add first events

                if second >= 0 then
                    add second 1s

                if leader >= 0 then
                    add leader 1s

                true

        let private run shard =
            let active = ResizeArray<struct (Watch * int * int)>()
            let buf = Array.zeroCreate<byte> 512
            let mutable fds = Array.zeroCreate<Descriptor> 64
            let mutable count = 0

            let add fd events =
                if count = fds.Length then
                    Array.Resize(&fds, count * 2)

                fds[count].fd <- fd
                fds[count].events <- events
                count <- count + 1

            add shard.pipe[0] 1s

            while true do
                let mutable added = Unchecked.defaultof<Watch>

                while shard.incoming.TryDequeue(&added) do
                    active.Add(struct (added, 0, 0))

                count <- 1
                let mutable kept = 0
                let mutable until = Int64.MaxValue
                let observed = Volatile.Read(&exits)

                for i = 0 to active.Count - 1 do
                    let struct (w, _, _) = active[i]
                    let start = count

                    if tryPack add w.ready.Task w.first w.second w.leader w.events then
                        active[kept] <- struct (w, start, count)
                        kept <- kept + 1

                        if w.generation >= 0L && w.generation <> observed then
                            until <- 0L
                        else
                            until <- min until w.deadline

                active.RemoveRange(kept, active.Count - kept)

                let timeout =
                    if until = Int64.MaxValue then
                        -1
                    else
                        int (Math.Clamp(until - Environment.TickCount64, 0L, int64 Int32.MaxValue))

                let rc =
                    if OperatingSystem.IsMacOS() then
                        pollDarwin (fds, uint32 count, timeout)
                    else
                        pollLinux (fds, unativeint count, timeout)

                let err = if rc < 0 then Marshal.GetLastPInvokeError() else 0

                if rc > 0 && fds[0].returned <> 0s then
                    read (shard.pipe[0], buf, unativeint buf.Length) |> ignore

                let now = Environment.TickCount64
                let generation = Volatile.Read(&exits)

                for i = active.Count - 1 downto 0 do
                    let struct (w, start, finish) = active[i]
                    // poll also returns POLLHUP, POLLERR and POLLNVAL unconditionally.
                    let mutable returned = 0s

                    if rc > 0 then
                        for j = start to finish - 1 do
                            returned <- returned ||| fds[j].returned

                    if
                        w.ready.Task.IsCompleted
                        || now >= w.deadline
                        || (w.generation >= 0L && w.generation <> generation)
                        || returned <> 0s
                        || (rc < 0 && err <> 4)
                    then
                        active[i] <- active[active.Count - 1]
                        active.RemoveAt(active.Count - 1)

                        if rc < 0 && err <> 4 then
                            w.ready.TrySetException(IOException $"poll failed (errno {err}).") |> ignore
                        else
                            w.ready.TrySetResult() |> ignore

        let private startup = Lock()
        let mutable private shards: Shard[] = [||]

        let start () =
            Sync.withLock startup (fun () ->
                if shards.Length = 0 then
                    let count = Math.Clamp(Environment.ProcessorCount, 2, 8)
                    let pending = ResizeArray<Shard>(count)

                    try
                        for _ = 1 to count do
                            pending.Add
                                {
                                    incoming = ConcurrentQueue<Watch>()
                                    pipe = wakePipe ()
                                }

                        let batch = pending.ToArray()

                        for i = 0 to count - 1 do
                            // Wait for publication so a failed Thread.Start can also roll back safely.
                            let worker () =
                                if Sync.withLock startup (fun () -> obj.ReferenceEquals(shards, batch)) then
                                    run batch[i]

                            Thread(ThreadStart worker, IsBackground = true, Name = $"Galatea poll {i}").Start()

                        shards <- batch
                    with _ ->
                        for shard in pending do
                            Array.iter (close >> ignore) shard.pipe

                        reraise ())

        let forChild pid = shards[pid % shards.Length]

        // pidfd_open is unavailable on macOS and older Linux kernels. Capture
        // the generation before waitpid to cover a signal racing registration.
        let private signals =
            lazy
                (PosixSignalRegistration.Create(
                    PosixSignal.SIGCHLD,
                    fun _ ->
                        Interlocked.Increment(&exits) |> ignore
                        Array.iter wake shards
                ))

        let generation fd =
            if fd < 0 then
                signals.Force() |> ignore
                Volatile.Read(&exits)
            else
                -1L

        let watch shard first second leader events deadline generation =
            let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            shard.incoming.Enqueue
                {
                    first = first
                    second = second
                    leader = leader
                    events = events
                    deadline = deadline
                    generation = generation
                    ready = ready
                }

            wake shard
            ready

        let interrupt shard (ready: TaskCompletionSource) =
            if ready.TrySetResult() then
                wake shard

    // Linux ties PDEATHSIG to the creating thread, even in a multithreaded parent.
    let workerCount = max 4 (min 16 Environment.ProcessorCount)

    let queueCapacity = 4096

    let private queue =
        let jobs = Channel.CreateBounded<unit -> unit>(queueCapacity)

        let work () =
            while true do
                let job = jobs.Reader.ReadAsync().AsTask().GetAwaiter().GetResult()
                job ()

        for i in 1..workerCount do
            Thread(ThreadStart work, IsBackground = true, Name = $"Galatea spawn {i}").Start()

        jobs.Writer

    [<RequireQualifiedAccess>]
    type Admission =
        | Immediate
        | Cleanup

    let enqueue admission job (ct: CancellationToken) =
        task {
            match admission with
            | Admission.Immediate -> return queue.TryWrite job
            | Admission.Cleanup ->
                // Critical rollback waits for space under the direct command's deadline.
                try
                    do! queue.WriteAsync(job, ct)
                    return true
                with :? OperationCanceledException when ct.IsCancellationRequested ->
                    return false
        }

    let private resolveExecutable (paths: string[]) (command: string) =
        if Path.IsPathFullyQualified command then
            Some command
        elif command.Contains '/' || String.IsNullOrWhiteSpace command then
            None
        else
            paths
            |> Array.map (fun dir -> Path.Combine(dir, command))
            |> Array.tryFind (fun path ->
                UnixFileStatus.tryExecutableMode path
                |> Option.exists (fun mode -> int mode &&& 0xf000 = 0x8000 && access (path, 1 (* X_OK *) ) = 0))

    type Streams =
        | Merged
        | Pty
        | Separate
        | Mcp

    let hasNul = List.exists (fun (s: string) -> s.Contains '\000')

    let launch admission streams command args (cwd: string) env (ct: CancellationToken) =
        let reply =
            TaskCompletionSource<Result<int * int[], string>>(TaskCreationOptions.RunContinuationsAsynchronously)

        let run () =
            // Shell and MCP owners supply their own filtered environments.
            let clean =
                if streams = Separate then
                    Config.filterLaunchEnv env
                else
                    env

            let paths =
                clean
                |> Map.tryFind "PATH"
                |> Option.defaultValue ""
                |> _.Split(':')
                |> Array.filter Path.IsPathFullyQualified

            let searchPaths =
                if (streams = Separate || streams = Mcp) && paths.Length = 0 then
                    [| "/usr/bin"; "/bin" |]
                else
                    paths

            let mode, childEnv =
                match streams with
                | Merged -> 0, clean
                | Pty -> 1, clean
                | Mcp
                | Separate -> 2, Map.add "PATH" (String.Join(":", searchPaths)) clean

            let vars = Map.toList childEnv |> List.map (fun (k, v) -> k + "=" + v)

            if hasNul (cwd :: command :: args) || hasNul vars then
                Error "NUL in launch arguments."
            else
                match resolveExecutable searchPaths command with
                | None -> Error $"Executable not found: {command}"
                | Some exe ->
                    let pid, fds = invoke exe (command :: args) vars cwd mode 9

                    if pid < 0 then
                        Error $"Cannot spawn {command} (errno {-pid}): {(Win32Exception(-pid)).Message}"
                    else
                        Ok(pid, fds)

        // Cancellation may win until a worker takes ownership. Once started,
        // always deliver the PID so the caller can terminate and reap it.
        let mutable claimed = 0

        let cancel () =
            if Interlocked.Exchange(&claimed, 1) = 0 then
                reply.TrySetResult(Error "Launch cancelled.") |> ignore

        let job () =
            if Interlocked.Exchange(&claimed, 1) = 0 then
                try
                    PollReactor.start ()

                    reply.SetResult(
                        if ct.IsCancellationRequested then
                            Error "Launch cancelled."
                        else
                            run ()
                    )
                // boundary: a failed native launch must never terminate the persistent spawner.
                with ex ->
                    reply.SetResult(Error ex.Message)

        task {
            use _cancel = ct.Register cancel

            if not reply.Task.IsCompleted then
                let! accepted = enqueue admission job ct

                if not accepted then
                    reply.TrySetResult(Error "Process launch queue full.") |> ignore

            return! reply.Task
        }

    let retry () =
        let code = Marshal.GetLastPInvokeError()
        code = 4 || code = (if OperatingSystem.IsMacOS() then 35 else 11)

    [<Struct; NoEquality; NoComparison>]
    type private WriteResult =
        | Closed
        | Written of count: int
        | Blocked of ready: TaskCompletionSource

    [<Sealed; NoEquality; NoComparison>]
    type Child(pid, fds: int[], emit: bool -> byte[] -> int -> unit) =
        let gate = Lock()
        let shard = PollReactor.forChild pid
        let mutable reaped = false
        let mutable killAt = None
        let mutable reading = None
        let mutable writing = None

        let closeFd i =
            if fds[i] >= 0 then
                if i = 0 then
                    Option.iter (PollReactor.interrupt shard) writing

                close fds[i] |> ignore
                fds[i] <- -1

        let poll () =
            Sync.withLock gate (fun () ->
                let mutable exitCode = 0

                match galatea_waitpid (pid, 0, &exitCode) with
                | 0 ->
                    if killAt |> Option.exists (fun deadline -> Environment.TickCount64 >= deadline) then
                        kill (-pid, 9) |> ignore
                        killAt <- None

                    None
                | status ->
                    // A failed wait also ends PID ownership. Never signal a possibly reused PID.
                    reaped <- true
                    killAt <- None
                    Some(if status = 1 then exitCode else status))

        let completion =
            backgroundTask {
                let leader = PollReactor.exitFd pid
                let buf = Array.zeroCreate<byte> 8192

                let drain i =
                    let mutable more = true
                    let mutable chunks = 0

                    while more && fds[i] >= 0 && chunks < 16 do
                        let n = int (read (fds[i], buf, unativeint buf.Length))

                        if n > 0 then
                            emit (i = 2) buf n
                            chunks <- chunks + 1
                        else
                            if n = 0 || not (retry ()) then
                                closeFd i

                            more <- false

                    chunks = 16

                try
                    let mutable status = None
                    // An escaped writer must not extend completion indefinitely after leader exit.
                    let mutable tailBatches = 16

                    while status.IsNone || tailBatches > 0 do
                        let generation = PollReactor.generation leader

                        if status.IsNone then
                            status <- poll ()

                        let full = drain 1
                        let busy = drain 2 || full

                        if status.IsSome then
                            tailBatches <- if busy then tailBatches - 1 else 0

                        if busy then
                            do! Task.Yield()
                        elif status.IsNone then
                            let wait =
                                Sync.withLock gate (fun () ->
                                    let deadline = defaultArg killAt Int64.MaxValue

                                    let deadline =
                                        if fds[1] < 0 && fds[2] < 0 && leader < 0 then
                                            min deadline (Environment.TickCount64 + 50L)
                                        else
                                            deadline

                                    let ready = PollReactor.watch shard fds[1] fds[2] leader 1s deadline generation
                                    reading <- Some ready
                                    ready.Task)

                            do! wait

                    return
                        if status.Value >= 0 then
                            Ok status.Value
                        else
                            Error $"waitpid failed (errno {-status.Value})."
                finally
                    Sync.withLock gate (fun () ->
                        if not reaped then
                            kill (-pid, 9) |> ignore

                            let mutable exitCode = 0
                            galatea_waitpid (pid, 1, &exitCode) |> ignore

                            reaped <- true

                        if leader >= 0 then
                            close leader |> ignore

                        for i in 0..2 do
                            closeFd i)
            }

        member _.Completion = completion

        member _.CloseInput() =
            Sync.withLock gate (fun () -> closeFd 0)

        member _.Terminate(graceMs: int) =
            Sync.withLock gate (fun () ->
                if not reaped then
                    if killAt.IsNone then
                        kill (-pid, 15) |> ignore

                    killAt <- Some(min (defaultArg killAt Int64.MaxValue) (Environment.TickCount64 + int64 graceMs))
                    Option.iter (PollReactor.interrupt shard) reading)

            completion

        member _.Write(bytes: byte[], eof, onWrite: int -> int -> unit, ct: CancellationToken) =
            task {
                let mutable pos = 0

                while pos >= 0 && pos < bytes.Length do
                    ct.ThrowIfCancellationRequested()

                    let result =
                        Sync.withLock gate (fun () ->
                            if reaped || fds[0] < 0 then
                                Closed
                            else
                                let n = int (write (fds[0], &bytes[pos], unativeint (bytes.Length - pos)))

                                if n = 0 || (n < 0 && retry ()) then
                                    let ready = PollReactor.watch shard fds[0] -1 -1 4s Int64.MaxValue -1L
                                    writing <- Some ready
                                    Blocked ready
                                elif n < 0 then
                                    Closed
                                else
                                    // Record successful bytes before reaping can close stdin and freeze the review tail.
                                    onWrite pos n
                                    Written n)

                    match result with
                    | Blocked ready ->
                        use _cancel = ct.Register(fun () -> PollReactor.interrupt shard ready)
                        do! ready.Task
                    | Closed -> pos <- -1
                    | Written n -> pos <- pos + n

                if eof || bytes.Length = 0 then
                    Sync.withLock gate (fun () ->
                        if bytes.Length = 0 && (reaped || fds[0] < 0) then
                            pos <- -1
                        elif eof then
                            closeFd 0)

                return pos >= 0
            }

module Process =
    let spawnDetached exe args env cwd =
        if Spawn.hasNul (cwd :: exe :: args) || Spawn.hasNul env then
            raise (ArgumentException "NUL in launch arguments.")

        let pid, pipes = Spawn.invoke exe (exe :: args) env cwd 0 0

        if pid < 0 then
            raise (Win32Exception(-pid))

        for fd in pipes do
            if fd >= 0 then
                Spawn.close fd |> ignore

        pid

    let waitDetached pid block =
        let mutable code = 0
        Spawn.galatea_waitpid (pid, (if block then 1 else 0), &code) <> 0

    let killDetached pid signal = Spawn.kill (pid, signal) |> ignore

    // Replacing each invalid byte with at most one byte preserves output budgets.
    let internal outputEncoding =
        Encoding.GetEncoding(65001, EncoderFallback.ReplacementFallback, DecoderReplacementFallback("?"))

    let internal utf8PrefixLength (bytes: byte[]) (count: int) =
        match Rune.DecodeLastFromUtf8(ReadOnlySpan(bytes, 0, count)) with
        | Buffers.OperationStatus.NeedMoreData, _, partial -> count - partial
        | _ -> count

    // The shim returns nonblocking descriptors. Keep them under Child's PID lock and polling
    // loop so neither a full stdin pipe nor an inherited stderr can pin a managed worker.
    let internal spawnSeparate (command: string) args env (maxBufferedBytes: int) ct =
        task {
            let cwd = Environment.CurrentDirectory

            let command =
                if command.Contains '/' then
                    Path.Combine(cwd, command)
                else
                    command

            let! launch =
                Spawn.launch Spawn.Admission.Immediate Spawn.Mcp command args cwd env ct

            let streams (pid, fds) =
                let input = Pipe(PipeOptions(useSynchronizationContext = false))

                let output =
                    Pipe(PipeOptions(pauseWriterThreshold = int64 maxBufferedBytes, useSynchronizationContext = false))

                let emit error (buf: byte[]) n =
                    if not error then
                        let flush = output.Writer.WriteAsync(ReadOnlyMemory(buf, 0, n))

                        if not flush.IsCompleted then
                            output.Writer.CancelPendingFlush()
                            Sync.observeFault (flush.AsTask())
                            raise (IOException "Server output buffer full.")

                        flush.GetAwaiter().GetResult() |> ignore

                let child = Spawn.Child(pid, fds, emit)
                let stdin, stdout = input.Writer.AsStream(), output.Reader.AsStream()

                let forward =
                    task {
                        use reader = input.Reader.AsStream()
                        let buffer = Array.zeroCreate<byte> 8192
                        let mutable sending = true

                        while sending do
                            let! n = reader.ReadAsync(buffer.AsMemory())

                            let chunk = if n = buffer.Length then buffer else buffer[.. n - 1]
                            let! sent = child.Write(chunk, (n = 0), (fun _ _ -> ()), CancellationToken.None)

                            sending <- n > 0 && sent
                    }

                let finish =
                    task {
                        try
                            let! _ = child.Completion
                            ()
                        finally
                            output.Writer.Complete()
                    }

                let drained = Task.WhenAll(forward, finish)
                Sync.observeFault drained

                let close () =
                    task {
                        child.CloseInput()
                        child.Terminate 0 |> ignore
                        stdin.Dispose()
                        use _output = stdout
                        let! _ = drained.WaitAsync(TimeSpan.FromSeconds 2.)
                        ()
                    }

                stdin, stdout, (fun () -> close () :> Task)

            return Result.map streams launch
        }

    let internal runDirectWith admission (request: DirectRequest) (ct: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            deadline.CancelAfter(max 0 request.timeoutMs)
            use stdout = new MemoryStream()
            use stderr = new MemoryStream()
            let mutable left = max 0 request.maxOutputBytes
            let mutable truncated = false

            let emit error buf n =
                let keep = min left n
                (if error then stderr else stdout).Write(buf, 0, keep)
                left <- left - keep
                truncated <- truncated || n > keep

            let! started =
                Spawn.launch
                    admission
                    Spawn.Separate
                    request.command
                    request.args
                    request.cwd
                    request.env
                    deadline.Token

            match started with
            | Error reason ->
                ct.ThrowIfCancellationRequested()

                let message =
                    if deadline.IsCancellationRequested then
                        "Process timed out."
                    else
                        reason

                return Error message
            | Ok(pid, fds) ->
                let child = Spawn.Child(pid, fds, emit)

                try
                    // Tools that ignore stdin may exit successfully before we finish writing.
                    let! _ = child.Write(request.stdin, true, (fun _ _ -> ()), deadline.Token)
                    deadline.Token.ThrowIfCancellationRequested()
                    let! code = child.Completion.WaitAsync(deadline.Token)

                    let capture status =
                        {
                            exitCode = status
                            stdout = stdout.ToArray()
                            stderr = stderr.ToArray()
                            truncated = truncated
                        }

                    return Result.map capture code
                with :? OperationCanceledException ->
                    let! _ = child.Terminate 100
                    ct.ThrowIfCancellationRequested()
                    return Error "Process timed out."
        }

    let runDirect = runDirectWith Spawn.Admission.Immediate

    let internal sandboxProbe =
        lazy
            (task {
                match Sandbox.probeCommand () with
                | None -> return SandboxAvailability.Unavailable "Unsupported platform."
                | Some(command, args) ->
                    let request =
                        {
                            command = command
                            args = args
                            cwd = "/"
                            env = Map.empty
                            stdin = [||]
                            timeoutMs = 5000
                            maxOutputBytes = 512
                        }

                    try
                        match! runDirect request CancellationToken.None with
                        | Ok r when r.exitCode = 0 -> return SandboxAvailability.Available
                        | Ok r -> return SandboxAvailability.Unavailable(outputEncoding.GetString(r.stderr).Trim())
                        | Error reason -> return SandboxAvailability.Unavailable reason
                    // boundary: probe failures must require consent, including failure of the process runner.
                    with _ ->
                        return SandboxAvailability.Unavailable "Sandbox probe failed."
            })

type private RingStorage =
    | Buffer of byte[]
    | Snapshot of string

type private Ring(capacity: int) =
    let mutable storage = Buffer(Array.zeroCreate<byte> capacity)
    let mutable next = 0
    let mutable count = 0
    let mutable dropped = false

    let text () =
        match storage with
        | Snapshot value -> value
        | Buffer data ->
            let start = (next + capacity - count) % capacity
            let first = min count (capacity - start)

            if first = count then
                Process.outputEncoding.GetString(data, start, count)
            else
                let bytes = Array.zeroCreate count
                Buffer.BlockCopy(data, start, bytes, 0, first)
                Buffer.BlockCopy(data, 0, bytes, first, count - first)
                Process.outputEncoding.GetString bytes

    member _.BufferBytes =
        match storage with
        | Buffer data -> data.Length
        | Snapshot _ -> 0

    member _.SnapshotLength =
        match storage with
        | Buffer _ -> 0
        | Snapshot value -> value.Length

    member _.Freeze() = storage <- Snapshot(text ())

    member _.Add(bytes: byte[], offset, n) =
        let data =
            match storage with
            | Buffer data -> data
            | Snapshot _ -> invalidOp "Write after process completion."

        let size = min capacity n
        let first = min size (capacity - next)
        Buffer.BlockCopy(bytes, offset + n - size, data, next, first)
        Buffer.BlockCopy(bytes, offset + n - size + first, data, 0, size - first)
        next <- (next + size) % capacity
        dropped <- dropped || n > capacity - count
        count <- min capacity (count + size)

    member _.Text(clear) =
        let result = text (), dropped

        if clear then
            match storage with
            | Snapshot _ -> storage <- Snapshot ""
            | Buffer _ -> ()

            count <- 0
            dropped <- false

        result

[<Sealed; NoEquality; NoComparison>]
type private Session(id, req: ExecRequest, maxLogBytes, ct, release, plan, shellEnvironment) =
    let mutable cleanup = ignore
    let summary = { procId = id; launchCommand = req.cmd }

    let path = Path.Combine(req.logDir, $"proc-{id}.log")
    let gate = Lock()
    let output, recentStdin, recentOutput = Ring(65536), Ring(4096), Ring(4096)
    let mutable lastOutput = Environment.TickCount64
    let mutable sending = 0
    let mutable logError = None

    let start (log: FileStream) =
        let mutable left = maxLogBytes

        let emit _ buf n =
            Sync.withLock gate (fun () ->
                output.Add(buf, 0, n)
                recentOutput.Add(buf, 0, n)
                lastOutput <- Environment.TickCount64)

            if left > 0 then
                let size = min left n

                try
                    log.Write(buf, 0, size)
                    left <- left - size
                with :? IOException as ex ->
                    logError <- Some ex.Message
                    left <- 0

        backgroundTask {
            let mode = if req.pty then Spawn.Pty else Spawn.Merged

            match
                Storage.protect (fun () -> Sandbox.prepare plan req.pty req.cwd req.cmd (shellEnvironment req.env))
            with
            | Error reason -> return Error reason
            | Ok(command, args, env, close) ->
                cleanup <- close
                let! result = Spawn.launch Spawn.Admission.Immediate mode command args req.cwd env ct
                return result |> Result.map (fun (pid, fds) -> Spawn.Child(pid, fds, emit))
        }

    let openLog () =
        Directory.CreateDirectory req.logDir |> ignore
        UnixFileStatus.createPrivateFile path

    // The table reserves the slot synchronously. Opening the per-process
    // log must not hold up admission or lifecycle operations for other slots.
    let opened =
        backgroundTask {
            do! Task.Yield()
            return Storage.protect openLog
        }

    let ready =
        backgroundTask {
            match! opened with
            | Error reason -> return Error reason
            | Ok stream -> return! start stream
        }

    let launchedTask =
        backgroundTask {
            match! ready with
            | Ok _ -> return true
            | Error _ -> return false
        }

    let completed =
        backgroundTask {
            try
                match! opened with
                | Error reason -> return Error reason
                | Ok stream ->
                    try
                        use _log = stream

                        match! ready with
                        | Error reason ->
                            UnixFileStatus.deleteTemp path
                            return Error reason
                        | Ok child ->
                            let! status = child.Completion

                            return
                                match logError with
                                | Some msg -> Error msg
                                | None -> status
                    with :? IOException as ex ->
                        return Error ex.Message
            finally
                Sync.withLock gate (fun () ->
                    output.Freeze()
                    recentStdin.Freeze()
                    recentOutput.Freeze())

                Storage.protect cleanup |> ignore
                release ()
        }

    member _.Summary = summary
    member _.Launched = launchedTask
    member _.Finished = completed.IsCompleted
    member _.Completion = completed

    member _.BufferUsage =
        Sync.withLock gate (fun () ->
            output.BufferBytes + recentStdin.BufferBytes + recentOutput.BufferBytes, output.SnapshotLength)

    member _.Context =
        Sync.withLock gate (fun () ->
            {
                launchCommand = req.cmd
                cwd = req.cwd
                confined = plan.IsConfined
                recentStdin = fst (recentStdin.Text false)
                recentOutput = fst (recentOutput.Text false)
            })

    member _.Kill(graceMs) =
        backgroundTask {
            let! started = ready
            Result.iter (fun (child: Spawn.Child) -> child.Terminate(max 0 graceMs) |> ignore) started
            let! result = completed
            return Result.map ignore result
        }

    member _.Send(input: string, eof, token: CancellationToken) =
        task {
            match! ready with
            | Error reason -> return Error reason
            | Ok _ when Interlocked.CompareExchange(&sending, 1, 0) <> 0 -> return Error "Concurrent stdin write."
            | Ok child ->
                try
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                    deadline.CancelAfter 15000
                    let bytes = Encoding.UTF8.GetBytes(if req.pty && eof then input + "\004" else input)

                    let record offset n =
                        Sync.withLock gate (fun () -> recentStdin.Add(bytes, offset, n))

                    try
                        let! sent = child.Write(bytes, eof && not req.pty, record, deadline.Token)
                        return if sent then Ok() else Error "Process stdin closed."
                    with :? OperationCanceledException when not token.IsCancellationRequested ->
                        return Error "Stdin write timed out."
                finally
                    Volatile.Write(&sending, 0)
        }

    member _.Collect(waitMs: int, stall: int option, quiet, token: CancellationToken) =
        task {
            let! started = ready
            token.ThrowIfCancellationRequested()

            match started with
            | Error reason ->
                let! _ = completed
                return Error reason
            | Ok _ ->
                let start = Environment.TickCount64
                let deadline = start + int64 waitMs
                let mutable waiting = true
                let mutable stalled = false

                while waiting && not completed.IsCompleted do
                    let last = Sync.withLock gate (fun () -> max start lastOutput)

                    let quietAt =
                        stall
                        |> Option.map (fun ms -> last + int64 ms)
                        |> Option.defaultValue Int64.MaxValue

                    let now = Environment.TickCount64
                    let remaining = min quietAt deadline - now

                    if remaining <= 0L then
                        stalled <- not quiet && quietAt <= deadline
                        waiting <- false
                    else
                        try
                            let! _ = completed.WaitAsync(TimeSpan.FromMilliseconds(float remaining), token)
                            ()
                        with :? TimeoutException ->
                            ()

                let reply state =
                    let text, truncated = Sync.withLock gate (fun () -> output.Text true)

                    {
                        procId = id
                        status = state
                        output = text
                        truncated = truncated
                        logPath = path
                    }

                if completed.IsCompleted then
                    let! result = completed
                    return Result.map (ProcessStatus.Exited >> reply) result
                else
                    let state =
                        if stalled then
                            ProcessStatus.Stalled
                        else
                            ProcessStatus.Running

                    return Ok(reply state)
        }

[<Sealed; NoEquality; NoComparison>]
type ProcessTable(?maxConcurrent: int, ?maxLogBytes: int, ?onChanged: ProcessChange -> unit, ?config: AppConfig) =
    let shellEnvironment =
        Sandbox.shellEnvironment Environment.GetEnvironmentVariable config

    let cap = defaultArg maxLogBytes (16 * 1024 * 1024)
    let gate = Lock()
    let limit = defaultArg maxConcurrent 2048
    let mutable active = 0

    let release () =
        Interlocked.Decrement(&active) |> ignore

    let sessions = Dictionary<string, Session>()
    let finished = Queue<string>()
    let mutable shutdown: Task option = None

    let listActive () =
        Sync.withLock gate (fun () ->
            [
                for s in sessions.Values do
                    if not s.Finished then
                        s.Summary
            ])

    let notify = defaultArg onChanged ignore

    // Publish start only after launch succeeds, strictly before returning to Exec and before stop.
    let retain (session: Session) =
        let started =
            TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

        let lifecycle =
            task {
                let mutable emitted = false

                try
                    let! ok = session.Launched

                    if ok then
                        try
                            notify (ProcessChange.Started session.Summary)
                            emitted <- true
                            started.TrySetResult true |> ignore
                        with ex ->
                            started.TrySetException ex |> ignore
                    else
                        started.TrySetResult false |> ignore

                    let! _ = session.Completion
                    ()
                finally
                    started.TrySetResult false |> ignore
                    let id = session.Summary.procId

                    Sync.withLock gate (fun () ->
                        if shutdown.IsNone then
                            if emitted then
                                finished.Enqueue id

                                if finished.Count > 256 then
                                    sessions.Remove(finished.Dequeue()) |> ignore
                            else
                                sessions.Remove id |> ignore)

                    if emitted then
                        notify (ProcessChange.Stopped id)
            }

        Sync.observeFault lifecycle
        started.Task

    let find id =
        Sync.withLock gate (fun () ->
            match sessions.TryGetValue id with
            | true, session -> Some session
            | false, _ -> None)

    let withSession id action =
        match find id with
        | Some session -> action session
        | None -> Task.FromResult(Error "Unknown process.")

    member _.Exec(req: ExecRequest, ct: CancellationToken, plan: ExecutionPlan) =
        task {
            ct.ThrowIfCancellationRequested()

            let start =
                Sync.withLock gate (fun () ->
                    if shutdown.IsSome then
                        Error "Process table closed."
                    elif Volatile.Read(&active) >= limit then
                        Error "Process limit reached."
                    else
                        let id = Guid.NewGuid().ToString "N"
                        Interlocked.Increment(&active) |> ignore

                        let session =
                            try
                                Session(id, req, cap, ct, release, plan, shellEnvironment)
                            with _ ->
                                // boundary: construction failed before the completion task took the slot.
                                release ()
                                reraise ()

                        sessions.Add(id, session)
                        Ok session)

            match start with
            | Error reason -> return Error reason
            | Ok session ->
                let started = retain session

                try
                    let! _ = started.WaitAsync ct
                    return! session.Collect((if req.background then 0 else req.waitMs), req.stallTimeoutMs, false, ct)
                with :? OperationCanceledException ->
                    let! _ = session.Kill 100
                    return! Task.FromCanceled<Result<ProcessReply, string>>(ct)
        }

    member _.Wait(procId, waitMs, stallTimeoutMs, ct) =
        withSession procId (fun s -> s.Collect(waitMs, stallTimeoutMs, false, ct))

    member _.Send(procId, input, sendEof, waitMs, ct) =
        withSession procId (fun s ->
            task {
                match! s.Send(input, sendEof, ct) with
                | Error reason -> return Error reason
                | Ok() -> return! s.Collect(waitMs, Some 100, true, ct)
            })

    member _.Kill(procId, graceMs) =
        withSession procId (fun s -> s.Kill graceMs)

    member _.ListActive() = listActive ()

    member _.TryGetContext(procId) = find procId |> Option.map _.Context

    member internal _.TryGetBufferUsage(procId) = find procId |> Option.map _.BufferUsage

    member _.DisposeAsync() =
        let work =
            Sync.withLock gate (fun () ->
                match shutdown with
                | Some work -> work
                | None ->
                    let work = Task.WhenAll [| for s in sessions.Values -> s.Kill 100 |] :> Task
                    shutdown <- Some work
                    sessions.Clear()
                    finished.Clear()
                    work)

        ValueTask work

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()

    interface IDisposable with
        member this.Dispose() =
            this.DisposeAsync().AsTask().GetAwaiter().GetResult()
