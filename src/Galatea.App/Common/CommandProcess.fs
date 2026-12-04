namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks

/// An owned, non-interactive command with separate captured output channels.
type ICommandProcess =
    inherit IDisposable

    abstract StandardOutput: Stream
    abstract StandardError: Stream
    abstract WaitForExitAsync: CancellationToken -> Task<int>
    abstract Stop: unit -> unit


module internal ProcessGroup =
    [<DllImport("libc", SetLastError = true)>]
    extern int kill(int pid, int signal)

    let tryStop signal hasExited =
        let send () =
            let signaled, error = signal ()

            if signaled <> 0 && error <> 3 then
                raise (ComponentModel.Win32Exception(error))

            signaled = 0

        if send () then
            true
        elif hasExited () then
            // The first signal may precede setsid, so confirm the group after the child exits.
            send () |> ignore
            true
        else
            false

    let stopper grouped (child: Process) =
        let pid = child.Id
        let mutable groupStopped = false

        fun () ->
            if grouped && not groupStopped then
                groupStopped <-
                    tryStop
                        (fun () ->
                            let signaled = kill (-pid, 9)
                            signaled, Marshal.GetLastPInvokeError())
                        (fun () -> child.HasExited)

            if not groupStopped then
                try
                    if not child.HasExited then
                        child.Kill true
                with :? InvalidOperationException when child.HasExited ->
                    ()

/// Starts commands with separate output pipes.
type CommandProcess =
    static member internal StartPrepared(info: ProcessStartInfo, grouped: bool, failureMessage: string) =
        let child = new Process(StartInfo = info)
        let lifecycle = obj ()
        let lifetime = new CancellationTokenSource()
        let mutable disposed = false

        try
            if not (child.Start()) then
                raise (IOException failureMessage)

            let stop = ProcessGroup.stopper grouped child

            let owned =
                { new ICommandProcess with
                    member _.StandardOutput = child.StandardOutput.BaseStream
                    member _.StandardError = child.StandardError.BaseStream

                    member _.WaitForExitAsync(cancellation) =
                        task {
                            use linked =
                                lock lifecycle (fun () ->
                                    if disposed then
                                        raise (
                                            OperationCanceledException(
                                                "The command was disposed.",
                                                CancellationToken(true)
                                            )
                                        )

                                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token))

                            let waiting =
                                lock lifecycle (fun () ->
                                    if disposed then
                                        Task.FromCanceled(CancellationToken(true))
                                    else
                                        child.WaitForExitAsync linked.Token)

                            do! waiting

                            return
                                lock lifecycle (fun () ->
                                    if disposed then
                                        raise (
                                            OperationCanceledException(
                                                "The command was disposed.",
                                                CancellationToken(true)
                                            )
                                        )

                                    if grouped then
                                        stop ()

                                    child.ExitCode)
                        }

                    member _.Stop() =
                        lock lifecycle (fun () ->
                            if not disposed then
                                stop ())

                    member _.Dispose() =
                        lock lifecycle (fun () ->
                            if not disposed then
                                disposed <- true

                                try
                                    lifetime.Cancel()
                                    stop ()
                                finally
                                    child.Dispose()
                                    lifetime.Dispose())
                }

            owned, child.StandardInput.BaseStream
        with _ ->
            child.Dispose()
            lifetime.Dispose()
            reraise ()


    static member internal StartWithInput
        (program: string, arguments: string list, directory: string, ?keepEnvironment: string -> bool)
        =
        let setsid = "/usr/bin/setsid"
        let grouped = OperatingSystem.IsLinux() && File.Exists setsid

        let executable, arguments =
            if grouped then
                setsid, program :: arguments
            else
                program, arguments

        let info =
            ProcessStartInfo(executable, WorkingDirectory = directory, UseShellExecute = false)

        for argument in arguments do
            info.ArgumentList.Add argument

        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true

        keepEnvironment
        |> Option.iter (fun keep ->
            for name in info.Environment.Keys |> Seq.toArray do
                if not (keep name) then
                    info.Environment.Remove name |> ignore)

        CommandProcess.StartPrepared(info, grouped, "The command did not start.")

    static member Start(command: string, directory: string) : ICommandProcess =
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

        let child, input =
            CommandProcess.StartWithInput(shell, [ "-c"; command ], directory)

        try
            input.Dispose()
            child
        with _ ->
            child.Dispose()
            reraise ()
