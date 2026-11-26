namespace Galatea.App.Transport

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

/// The background host of an application data directory. An interactive launch starts it when no shared host is
/// running; it outlives the terminal and exits after a period without clients or active Sessions.
module internal Supervisor =
    /// How long a background host waits without clients or running or waiting Sessions before it exits.
    let idleExit = TimeSpan.FromMinutes 5.

    let private startupLimit = TimeSpan.FromSeconds 60.

    module private Native =
        [<DllImport("libc", SetLastError = true)>]
        extern int setsid()

        [<DllImport("libc", SetLastError = true)>]
        extern int dup2(SafeFileHandle source, int destination)

        let redirect source destination =
            if dup2 (source, destination) = -1 then
                raise (
                    Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot redirect file descriptor %d{destination}.")
                )

    /// Leaves the launching terminal: a new Unix session receives no hangup when the terminal closes, and
    /// diagnostics go to the private log instead of the closed standard streams.
    let detach directory =
        let path = BackendDiscovery.supervisorLog directory

        let log =
            Native.setsid () |> ignore
            use input = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.Read)

            use output =
                File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.Read)

            Native.redirect input 0
            Native.redirect output 1
            Native.redirect output 2

            // Managed and native writes share the descriptor's file offset.
            new StreamWriter(Console.OpenStandardOutput(), AutoFlush = true)

        let writer = TextWriter.Synchronized log
        Console.SetOut writer
        Console.SetError writer

    let private launch directory =
        let executable =
            Environment.ProcessPath |> Option.ofObj |> Option.defaultValue "dotnet"

        let info =
            ProcessStartInfo(executable, UseShellExecute = false, CreateNoWindow = true)

        // A framework-dependent run names the application assembly; an apphost is the application itself.
        if String.Equals(Path.GetFileNameWithoutExtension executable, "dotnet", StringComparison.OrdinalIgnoreCase) then
            info.ArgumentList.Add(typeof<ClientTransport>.Assembly.Location)

        info.ArgumentList.Add "host"
        info.ArgumentList.Add "--background"
        info.Environment["GALATEA_HOME"] <- directory
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        let child = Process.Start info |> Option.ofObj |> Option.get
        child.StandardInput.Close()
        child

    let private logTail directory =
        try
            File.ReadAllLines(BackendDiscovery.supervisorLog directory)
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.tryLast
        with
        | :? IOException
        | :? UnauthorizedAccessException -> None

    /// Whether another process holds the supervisor lock, so a background host is starting or running.
    let private startingElsewhere directory =
        match BackendDiscovery.claimSupervisor directory with
        | Ok claim ->
            claim.Dispose()
            false
        | Error detail -> detail = BackendDiscovery.supervisorBusy

    /// The running shared host's socket path, starting the background host when none runs.
    let ensure directory (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            match BackendDiscovery.running directory with
            | Error detail -> return Error detail
            | Ok(Some path) -> return Ok path
            | Ok None ->
                cancellation.ThrowIfCancellationRequested()
                use child = launch directory
                use _stdout = child.StandardOutput
                use stderr = child.StandardError
                let errors = stderr.ReadToEndAsync cancellation
                let elapsed = Stopwatch.StartNew()
                let mutable outcome = None

                while outcome.IsNone do
                    cancellation.ThrowIfCancellationRequested()

                    match BackendDiscovery.running directory with
                    | Error detail -> outcome <- Some(Error detail)
                    | Ok(Some path) -> outcome <- Some(Ok path)
                    | Ok None when elapsed.Elapsed > startupLimit ->
                        outcome <- Some(Error "The background host did not start within 60 seconds.")
                    | Ok None when child.HasExited ->
                        let! diagnostics = errors
                        let diagnostics = diagnostics.Trim()
                        let lostRace = diagnostics = "galatea: " + BackendDiscovery.supervisorBusy

                        if lostRace && startingElsewhere directory then
                            do! Task.Delay(100, cancellation)
                        else
                            let detail =
                                if diagnostics <> "" && not lostRace then
                                    diagnostics
                                else
                                    logTail directory
                                    |> Option.defaultValue $"it exited with code %d{child.ExitCode}"

                            outcome <- Some(Error("The background host did not start: " + detail))
                    // A child that lost the supervisor lock to a concurrent launch exits; the winner starts
                    // listening, after loading configuration and starting its tools.
                    | Ok None -> do! Task.Delay(100, cancellation)

                return outcome.Value
        }

    /// The running shared host's socket path.
    let running directory =
        BackendDiscovery.running directory
        |> Result.bind (function
            | Some path -> Ok path
            | None -> Error "No background host is running.")
