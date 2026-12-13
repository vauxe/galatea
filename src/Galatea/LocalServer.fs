module internal Galatea.LocalServer

open System
open System.IO
open System.Net.Http
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Galatea.Cli
open Galatea.Server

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
    extern int galatea_waitpid(int pid, int block, int& code)

    [<DllImport("libc", ExactSpelling = true)>]
    extern int private kill(int pid, int signal)

    let private strip (name: string) =
        name.StartsWith("LD_", StringComparison.Ordinal)
        || name.StartsWith("DYLD_", StringComparison.Ordinal)
        || name.StartsWith("CORECLR_", StringComparison.Ordinal)
        || match name with
           | "DOTNET_STARTUP_HOOKS"
           | "SHELLOPTS"
           | "CDPATH"
           | "BASH_ENV"
           | "ENV"
           | "ZDOTDIR"
           | "NODE_OPTIONS"
           | "PYTHONPATH"
           | "RUBYOPT"
           | "PERL5OPT"
           | "GIT_SSH_COMMAND"
           | "GIT_EXEC_PATH"
           | "GIT_ASKPASS"
           | "SSH_ASKPASS"
           | "PROMPT_COMMAND" -> true
           | _ -> false

    let vector (strings: string list) run =
        let pointers = Array.zeroCreate<nativeint>(strings.Length + 1)

        try
            List.iteri (fun i value -> pointers[i] <- Marshal.StringToCoTaskMemUTF8 value) strings
            run pointers
        finally
            Array.iter Marshal.FreeCoTaskMem pointers

    let launch (home: string) (options: Listener) =
        let exe = nonNull Environment.ProcessPath
        // The shim calls setsid. Redirect all three streams before exec so the
        // daemon neither keeps the caller's pipes open nor writes to a closed pipe.
        let args =
            [
                "/bin/sh"
                "-c"
                "exec \"$@\" </dev/null >/dev/null 2>&1"
                "galatea"
                exe
                if Path.GetFileName exe = "dotnet" then
                    Path.Combine(AppContext.BaseDirectory, "galatea.dll")
                "server"
                "start"
                "--foreground"
                for endpoint in Option.toList options.endpoint do
                    "--listen"
                    endpoint.ToString()
                for file in Option.toList options.tokenFile do
                    "--token-file"
                    Path.GetFullPath file
            ]

        let vars =
            [
                yield "GALATEA_HOME=" + home
                for entry in Environment.GetEnvironmentVariables() |> Seq.cast<Collections.DictionaryEntry> do
                    let name = unbox<string> entry.Key

                    if name <> "GALATEA_HOME" && not (strip name) then
                        yield name + "=" + unbox<string> entry.Value
            ]

        let pipes = Array.zeroCreate 3

        let pid =
            vector args (fun argv ->
                vector vars (fun env ->
                    galatea_spawn ("/bin/sh", argv, env, Environment.CurrentDirectory, 0, 0, pipes)))

        if pid < 0 then
            raise (ComponentModel.Win32Exception(-pid))

        for fd in pipes do
            if fd >= 0 then
                use _pipe = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true)
                ()

        pid

    let exited pid =
        let mutable code = 0
        galatea_waitpid (pid, 0, &code) <> 0

    let reap pid =
        let mutable code = 0
        galatea_waitpid (pid, 1, &code) |> ignore

    let terminate pid =
        task {
            if not (exited pid) then
                kill (pid, 15) |> ignore
                let mutable waiting = true
                let mutable attempts = 50

                while waiting && attempts > 0 do
                    do! Task.Delay 20
                    waiting <- not (exited pid)
                    attempts <- attempts - 1

                if waiting then
                    kill (pid, 9) |> ignore
                    reap pid
        }

    // A long-lived interactive client remains the parent until it exits.
    let detach pid =
        let thread = Thread(ThreadStart(fun () -> reap pid), IsBackground = true)
        thread.Start()

let binaryHash =
    lazy
        (use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
         let buffer = Array.zeroCreate<byte> 65536

         let add path =
             use input = File.OpenRead path
             let mutable count = input.Read buffer

             while count > 0 do
                 hash.AppendData(buffer, 0, count)
                 count <- input.Read buffer

         if System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported then
             for file in
                 [
                     "galatea.dll"
                     "Galatea.Server.dll"
                     "Galatea.Engine.dll"
                     "Galatea.Core.dll"
                 ] do
                 add (Path.Combine(AppContext.BaseDirectory, file))
         else
             add (nonNull Environment.ProcessPath)

         Convert.ToHexString(hash.GetHashAndReset()))

let private timeout (ct: CancellationToken) =
    let source = CancellationTokenSource.CreateLinkedTokenSource ct
    source.CancelAfter(TimeSpan.FromSeconds 30.)
    source

let health home ct =
    task {
        use deadline = timeout ct

        try
            let! info = Client.getHealth home deadline.Token
            return Some info
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> return None
        | :? HttpRequestException as ex when
            (match ex.InnerException with
             | :? SocketException as e ->
                 e.SocketErrorCode = SocketError.ConnectionRefused
                 || e.SocketErrorCode = SocketError.AddressNotAvailable
             | :? FileNotFoundException -> true
             | _ -> false)
            ->
            return None
    }

let private serverLocked home =
    match UnixFileStatus.tryAcquireLock (Path.Combine(home, "server.lock")) with
    | Ok lease ->
        lease.Dispose()
        false
    | Error(UnixFileStatus.FileLockError.Busy _) -> true
    | Error _ -> false

let start home options (ct: CancellationToken) =
    task {
        ct.ThrowIfCancellationRequested()
        use deadline = timeout ct
        let pid = Spawn.launch home options
        let mutable reaped = false

        try
            let mutable ready = false

            while not ready do
                do! Task.Delay(40, deadline.Token)
                let! current = health home deadline.Token
                ready <- current |> Option.exists (fun info -> not info.draining)

                if not ready then
                    if not reaped && Spawn.exited pid then
                        // Another auto-start may own the lock but not yet be listening.
                        reaped <- true
                        deadline.CancelAfter(TimeSpan.FromSeconds 3.)

                    if reaped && not (serverLocked home) then
                        raise (
                            IOException
                                "Server exited during startup. Run galatea server start --foreground for diagnostics."
                        )

            if not reaped then
                Spawn.detach pid
        with ex ->
            if not reaped then
                do! Spawn.terminate pid

            Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
    }

let ensure home startIfMissing ct =
    task {
        let! current = health home ct
        let defaults = { endpoint = None; tokenFile = None }

        match current with
        | None ->
            if startIfMissing then
                do! start home defaults ct

            return startIfMissing
        | Some info ->
            if info.draining then
                raise (IOException "Server is shutting down.")

            if not info.hasTcpListener && info.binaryHash <> binaryHash.Value then
                let! stopped = Client.tryIdleUpgradeRestart home binaryHash.Value ct

                if stopped then
                    do! start home defaults ct

            return true
    }
