namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Galatea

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

module internal ManagedProcess =
    // A successful pump can finish before the process. A failed pump can leave a live writer blocked.
    let waitWithOutput (completion: Task<'T>) (output: Task) (stopped: Task) stop =
        task {
            let! first = Task.WhenAny(completion :> Task, stopped, output)

            if first = output && not output.IsCompletedSuccessfully then
                try
                    stop ()
                    let! _ = completion.WaitAsync ResourceCleanup.timeout
                    ()
                finally
                    output.GetAwaiter().GetResult()
            elif first = output then
                let! _ = Task.WhenAny(completion :> Task, stopped)
                ()

            return! completion.WaitAsync ResourceCleanup.timeout
        }

/// Starts commands with separate output pipes.
type CommandProcess =
    static member internal StartPrepared(info: ProcessStartInfo, grouped: bool, failureMessage: string) =
        let child = new Process(StartInfo = info)
        let lifecycle = Lock()
        let lifetime = new CancellationTokenSource()
        let mutable disposed = false

        let outputPipes = ResizeArray<StreamReader>(2)

        let release () =
            for pipe in outputPipes do
                pipe.Dispose()

            child.Dispose()
            lifetime.Dispose()

        try
            if not (child.Start()) then
                raise (IOException failureMessage)

            // Process relinquishes redirected readers once its StandardOutput/Error properties are accessed.
            if info.RedirectStandardOutput then
                outputPipes.Add child.StandardOutput

            if info.RedirectStandardError then
                outputPipes.Add child.StandardError

            let stop = ProcessGroup.stopper grouped child

            let owned =
                { new ICommandProcess with
                    member _.StandardOutput = child.StandardOutput.BaseStream
                    member _.StandardError = child.StandardError.BaseStream

                    member _.WaitForExitAsync(cancellation) =
                        task {
                            use linked =
                                Sync.withLock lifecycle (fun () ->
                                    if disposed then
                                        raise (
                                            OperationCanceledException(
                                                "The command was disposed.",
                                                CancellationToken(true)
                                            )
                                        )

                                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token))

                            let waiting =
                                Sync.withLock lifecycle (fun () ->
                                    if disposed then
                                        Task.FromCanceled(CancellationToken(true))
                                    else
                                        child.WaitForExitAsync linked.Token)

                            do! waiting

                            return
                                Sync.withLock lifecycle (fun () ->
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
                        Sync.withLock lifecycle (fun () ->
                            if not disposed then
                                stop ())

                    member _.Dispose() =
                        let claimed =
                            Sync.withLock lifecycle (fun () ->
                                if disposed then
                                    false
                                else
                                    disposed <- true
                                    true)

                        if claimed then
                            try
                                lifetime.Cancel()
                            finally
                                try
                                    stop ()
                                finally
                                    release ()
                }

            owned, child.StandardInput.BaseStream
        with _ ->
            release ()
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
