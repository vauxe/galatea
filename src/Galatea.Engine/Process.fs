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
        notifyAfterMs: int option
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
        notifyAt: DateTimeOffset option
    }

type ProcessContext =
    {
        launchCommand: string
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
open System.Collections.Generic
open System.ComponentModel
open System.IO
open System.IO.Pipelines
open System.Runtime.InteropServices
open System.Text
open Galatea

module private Spawn =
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

    // Linux ties PDEATHSIG to the creating thread, even in a multithreaded parent.
    let private queue =
        let jobs = new BlockingCollection<unit -> unit>(64)

        let work () =
            while true do
                let job = jobs.Take()
                job ()

        let worker = Thread(ThreadStart work, IsBackground = true, Name = "Galatea spawn")

        worker.Start()
        jobs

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

    let launch streams command args (cwd: string) env (ct: CancellationToken) =
        let reply =
            TaskCompletionSource<Result<int * int[], string>>(TaskCreationOptions.RunContinuationsAsynchronously)

        let run () =
            let clean = Config.filterLaunchEnv env

            let paths =
                clean
                |> Map.tryFind "PATH"
                |> Option.defaultValue ""
                |> _.Split(':')
                |> Array.filter Path.IsPathFullyQualified

            let searchPaths =
                if streams = Separate && paths.Length = 0 then
                    [| "/usr/bin"; "/bin" |]
                else
                    paths

            // Only the shell receives the engine-owned handoff directory.
            let shellEnv =
                match Map.tryFind "GALATEA_SHARED" env with
                | Some path -> Map.add "GALATEA_SHARED" path clean
                | None -> clean

            let mode, childEnv =
                match streams with
                | Merged -> 0, shellEnv
                | Pty -> 1, shellEnv
                | Separate -> 2, Map.add "PATH" (String.Join(":", searchPaths)) clean

            let vars = Map.toList childEnv |> List.map (fun (k, v) -> k + "=" + v)
            let hasNul = List.exists (fun (s: string) -> s.Contains '\000')

            if hasNul (cwd :: command :: args) || hasNul vars then
                Error "NUL in launch arguments."
            else
                match resolveExecutable searchPaths command with
                | None -> Error $"Executable not found: {command}"
                | Some exe ->
                    let fds = Array.zeroCreate 3

                    let invoke argv envp =
                        galatea_spawn (exe, argv, envp, cwd, mode, 9, fds)

                    let pid = withVector (command :: args) (fun argv -> withVector vars (invoke argv))

                    if pid < 0 then
                        Error $"Cannot spawn {command} (errno {-pid}): {(Win32Exception(-pid)).Message}"
                    else
                        Ok(pid, fds)

        let job () =
            try
                if ct.IsCancellationRequested then
                    reply.SetResult(Error "Launch cancelled.")
                else
                    reply.SetResult(run ())
            // boundary: a failed native launch must never terminate the persistent spawner.
            with ex ->
                reply.SetResult(Error ex.Message)

        if not (queue.TryAdd job) then
            reply.SetResult(Error "Spawn queue full.")

        reply.Task

    let retry () =
        let code = Marshal.GetLastPInvokeError()
        code = 4 || code = (if OperatingSystem.IsMacOS() then 35 else 11)

    [<Sealed; NoEquality; NoComparison>]
    type Child(pid, fds: int[], emit: bool -> byte[] -> int -> unit) =
        let gate = Lock()
        let mutable reaped = false
        let mutable killAt = None

        let closeFd i =
            if fds[i] >= 0 then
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
                        if status.IsNone then
                            status <- poll ()

                        let full = drain 1
                        let busy = drain 2 || full

                        if status.IsSome then
                            tailBatches <- if busy then tailBatches - 1 else 0

                        if busy then
                            do! Task.Yield()
                        elif status.IsNone then
                            do! Task.Delay 10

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

                    killAt <- Some(min (defaultArg killAt Int64.MaxValue) (Environment.TickCount64 + int64 graceMs)))

            completion

        member _.Write(bytes: byte[], eof, onWrite: int -> int -> unit, ct: CancellationToken) =
            task {
                let mutable pos = 0

                while pos >= 0 && pos < bytes.Length do
                    ct.ThrowIfCancellationRequested()

                    let n =
                        Sync.withLock gate (fun () ->
                            if reaped || fds[0] < 0 then
                                -1
                            else
                                let n = int (write (fds[0], &bytes[pos], unativeint (bytes.Length - pos)))
                                if n < 0 && retry () then 0 else n)

                    if n < 0 then
                        pos <- -1
                    elif n = 0 then
                        do! Task.Delay(10, ct)
                    else
                        onWrite pos n
                        pos <- pos + n

                if eof || bytes.Length = 0 then
                    Sync.withLock gate (fun () ->
                        if bytes.Length = 0 && (reaped || fds[0] < 0) then
                            pos <- -1
                        elif eof then
                            closeFd 0)

                return pos >= 0
            }

module Process =
    // Replacing each invalid byte with at most one byte preserves output budgets.
    let internal outputEncoding =
        Encoding.GetEncoding(65001, EncoderFallback.ReplacementFallback, DecoderReplacementFallback("?"))

    let internal utf8PrefixLength (bytes: byte[]) (count: int) =
        match Rune.DecodeLastFromUtf8(ReadOnlySpan(bytes, 0, count)) with
        | Buffers.OperationStatus.NeedMoreData, _, partial -> count - partial
        | _ -> count

    // The shim returns nonblocking descriptors. Keep them under Child's PID lock and polling
    // loop so neither a full stdin pipe nor an inherited stderr can pin a managed worker.
    let internal spawnSeparate (command: string) args (maxBufferedBytes: int) ct =
        task {
            let cwd = Environment.CurrentDirectory

            let command =
                if command.Contains '/' then
                    Path.Combine(cwd, command)
                else
                    command

            let! launch =
                Spawn.launch Spawn.Separate command args cwd (Config.currentLaunchEnv ()) ct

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

    let runDirect (request: DirectRequest) (ct: CancellationToken) =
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
                Spawn.launch Spawn.Separate request.command request.args request.cwd request.env deadline.Token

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

type private Ring(capacity: int) =
    let data = Array.zeroCreate<byte> capacity
    let mutable next = 0
    let mutable count = 0
    let mutable dropped = false

    member _.Add(bytes: byte[], offset, n) =
        let size = min capacity n
        let first = min size (capacity - next)
        Buffer.BlockCopy(bytes, offset + n - size, data, next, first)
        Buffer.BlockCopy(bytes, offset + n - size + first, data, 0, size - first)
        next <- (next + size) % capacity
        dropped <- dropped || n > capacity - count
        count <- min capacity (count + size)

    member _.Text(clear) =
        let start = (next + capacity - count) % capacity
        let first = min count (capacity - start)
        let bytes = Array.zeroCreate count
        Buffer.BlockCopy(data, start, bytes, 0, first)
        Buffer.BlockCopy(data, 0, bytes, first, count - first)
        let result = Process.outputEncoding.GetString bytes, dropped

        if clear then
            count <- 0
            dropped <- false

        result

[<Sealed; NoEquality; NoComparison>]
type private Session(id, req: ExecRequest, maxLogBytes, ct) =
    let summary =
        {
            procId = id
            launchCommand = req.cmd
            notifyAt =
                req.notifyAfterMs
                |> Option.map (fun ms -> DateTimeOffset.UtcNow.AddMilliseconds(float ms))
        }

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
            let! result = Spawn.launch mode "/bin/sh" [ "-c"; req.cmd ] req.cwd req.env ct
            return result |> Result.map (fun (pid, fds) -> Spawn.Child(pid, fds, emit))
        }

    let openLog () =
        Directory.CreateDirectory req.logDir |> ignore
        Storage.createPrivateFile path

    let ready, completed =
        match Storage.protect openLog with
        | Error reason -> Task.FromResult(Error reason), Task.FromResult(Error reason)
        | Ok stream ->
            let launch = start stream

            let finish =
                backgroundTask {
                    try
                        use _log = stream
                        let! started = launch

                        match started with
                        | Error reason ->
                            Storage.deleteTemp path
                            return Error reason
                        | Ok child ->
                            let! status = child.Completion

                            return
                                match logError with
                                | Some msg -> Error msg
                                | None -> status
                    with :? IOException as ex ->
                        return Error ex.Message
                }

            launch, finish

    member _.Summary = summary
    member _.Finished = completed.IsCompleted

    member _.Context =
        Sync.withLock gate (fun () ->
            {
                launchCommand = req.cmd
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
            let! started = ready

            match started with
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
            | Error reason -> return Error reason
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
type ProcessTable(?maxConcurrent: int, ?maxLogBytes: int) =
    let limit = defaultArg maxConcurrent 16
    let cap = defaultArg maxLogBytes (16 * 1024 * 1024)
    let gate = Lock()
    let sessions = OrderedDictionary<string, Session>()
    let mutable shutdown: Task option = None

    let find id =
        Sync.withLock gate (fun () ->
            match (sessions :> IDictionary<string, Session>).TryGetValue id with
            | true, session -> Some session
            | false, _ -> None)

    let withSession id action =
        match find id with
        | Some session -> action session
        | None -> Task.FromResult(Error "Unknown process.")

    member _.Exec(req: ExecRequest, ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            let start =
                Sync.withLock gate (fun () ->
                    let doneIds =
                        [
                            for KeyValue(id, s) in sessions do
                                if s.Finished then
                                    id
                        ]

                    if shutdown.IsSome then
                        Error "Process table closed."
                    elif sessions.Count - doneIds.Length >= limit then
                        Error "Process limit reached."
                    else
                        // Retain a bounded set of exit results for late waits.
                        if doneIds.Length >= limit then
                            sessions.Remove doneIds.Head |> ignore

                        let id = Guid.NewGuid().ToString "N"
                        let session = Session(id, req, cap, ct)
                        sessions.Add(id, session)
                        Ok session)

            match start with
            | Error reason -> return Error reason
            | Ok session ->
                try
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
                let! sent = s.Send(input, sendEof, ct)

                match sent with
                | Error reason -> return Error reason
                | Ok() -> return! s.Collect(waitMs, Some 100, true, ct)
            })

    member _.Kill(procId, graceMs) =
        withSession procId (fun s -> s.Kill graceMs)

    member _.ListActive() =
        Sync.withLock gate (fun () ->
            [
                for s in sessions.Values do
                    if not s.Finished then
                        s.Summary
            ])

    member _.TryGetContext(procId) = find procId |> Option.map _.Context

    member _.DisposeAsync() =
        Sync.withLock gate (fun () ->
            match shutdown with
            | Some work -> ValueTask work
            | None ->
                let work = Task.WhenAll [| for s in sessions.Values -> s.Kill 100 |]
                shutdown <- Some work
                sessions.Clear()
                ValueTask(work :> Task))

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()

    interface IDisposable with
        member this.Dispose() =
            this.DisposeAsync().AsTask().GetAwaiter().GetResult()
