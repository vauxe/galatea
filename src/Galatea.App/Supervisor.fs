namespace Galatea.App.Transport

open System
open Galatea.App.Common
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

/// The background host of an application data directory. An interactive launch starts it when no shared host is
/// running; it serves attached clients and drains work after they leave.
module internal Supervisor =
    let firstConnectionGrace = TimeSpan.FromSeconds 15.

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
        let info = HelperProcess.startInfo [ "host"; "--background" ]
        info.Environment["GALATEA_HOME"] <- directory

        let child =
            try
                Process.Start info
                |> Option.ofObj
                |> Option.defaultWith (fun () -> raise (IOException "Could not start the background host."))
            with :? Win32Exception as failure ->
                raise (IOException("Could not start the background host: " + failure.Message, failure))

        try
            child.StandardInput.Close()
            child
        with _ ->
            child.Dispose()
            reraise ()

    let private logTail directory =
        try
            File.ReadAllLines(BackendDiscovery.supervisorLog directory)
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.tryLast
        with
        | :? IOException
        | :? UnauthorizedAccessException -> None

    /// Attach with the real client so discovery itself never opens and drops a connection.
    let connect directory attach (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter startupLimit
            let token = deadline.Token
            let mutable child: (Process * Task<string>) option = None
            let mutable outcome = None

            let release (hostChild: Process) =
                hostChild.StandardOutput.Dispose()
                hostChild.StandardError.Dispose()
                hostChild.Dispose()

            let start () =
                let hostChild = launch directory

                try
                    child <- Some(hostChild, hostChild.StandardError.ReadToEndAsync token)
                with _ ->
                    release hostChild
                    reraise ()

            let startIfUnclaimed () =
                match BackendDiscovery.claimSupervisor directory with
                | Ok claim ->
                    claim.Dispose()
                    start ()
                | Error detail when detail = BackendDiscovery.supervisorBusy -> ()
                | Error detail -> outcome <- Some(Error detail)

            use _child =
                { new IAsyncDisposable with
                    member _.DisposeAsync() =
                        ValueTask(
                            task {
                                match child with
                                | Some(hostChild, errors) ->
                                    let stopping = deadline.CancelAsync()

                                    try
                                        do! (errors :> Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)
                                        do! stopping
                                    finally
                                        release hostChild
                                | None -> ()
                            }
                        )
                }

            try
                while outcome.IsNone do
                    token.ThrowIfCancellationRequested()

                    match! attach token with
                    | Error detail -> outcome <- Some(Error detail)
                    | Ok(Some connection) -> outcome <- Some(Ok connection)
                    | Ok None ->
                        match child with
                        | None -> startIfUnclaimed ()
                        | Some(hostChild, errors) when hostChild.HasExited ->
                            let! diagnostic = errors
                            let diagnostic = diagnostic.Trim()
                            let exitCode = hostChild.ExitCode
                            child <- None
                            release hostChild

                            if exitCode = 0 || diagnostic = "galatea: " + BackendDiscovery.supervisorBusy then
                                startIfUnclaimed ()
                            else
                                let detail =
                                    if diagnostic <> "" then
                                        diagnostic
                                    else
                                        logTail directory |> Option.defaultValue $"it exited with code %d{exitCode}"

                                outcome <- Some(Error("The background host did not start: " + detail))
                        | Some _ -> ()

                        if outcome.IsNone then
                            do! Task.Delay(100, token)

                return outcome.Value
            with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error $"The background host did not start within {startupLimit.TotalSeconds:F0} seconds."
        }
