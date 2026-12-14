module internal Galatea.LocalServer

open System
open System.IO
open System.Net.Http
open System.Net.Sockets
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Galatea.Cli
open Galatea.Engine
open Galatea.Server

module private Spawn =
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

    let launch (home: string) (options: Listener) =
        let exe = nonNull Environment.ProcessPath
        // The shim calls setsid. Redirect all three streams before exec so the
        // daemon neither keeps the caller's pipes open nor writes to a closed pipe.
        let args =
            [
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

        Process.spawnDetached "/bin/sh" args vars Environment.CurrentDirectory

    let terminate pid =
        task {
            if not (Process.waitDetached pid false) then
                Process.killDetached pid 15
                let mutable waiting = true
                let mutable attempts = 50

                while waiting && attempts > 0 do
                    do! Task.Delay 20
                    waiting <- not (Process.waitDetached pid false)
                    attempts <- attempts - 1

                if waiting then
                    Process.killDetached pid 9
                    Process.waitDetached pid true |> ignore
        }

    // A long-lived interactive client remains the parent until it exits.
    let detach pid =
        let thread =
            Thread(ThreadStart(fun () -> Process.waitDetached pid true |> ignore), IsBackground = true)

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
        use _probe = lease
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

                match current with
                | Some info when not info.draining ->
                    Protocol.requireCompatible info
                    ready <- true
                | Some _
                | None -> ()

                if not ready then
                    if not reaped && Process.waitDetached pid false then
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
    let launch () =
        task {
            do! start home { endpoint = None; tokenFile = None } ct
            return true
        }

    let rec probe retries =
        task {
            let! current = health home ct

            match current with
            | None when startIfMissing -> return! launch ()
            | None -> return false
            | Some info when retries > 0 && (info.draining || Protocol.canUpgrade binaryHash.Value info) ->
                let! stopped =
                    task {
                        try
                            if info.draining then
                                return false
                            else
                                return! Client.tryIdleUpgradeRestart home binaryHash.Value ct
                        with
                        | :? IOException -> return false
                        | :? HttpRequestException as ex when not ex.StatusCode.HasValue -> return false
                    }

                if stopped then
                    return! launch ()
                else
                    // Another client may have replaced the daemon since our health probe.
                    do! Task.Delay(40, ct)
                    return! probe (retries - 1)
            | Some info when info.draining -> return raise (IOException "Server is shutting down.")
            | Some info ->
                Protocol.requireCompatible info
                return true
        }

    probe 3
