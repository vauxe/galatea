namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks

/// An owned, non-interactive command with separate captured output channels.
type ICommandProcess =
    inherit IDisposable

    abstract StandardOutput: Stream
    abstract StandardError: Stream
    abstract WaitForExitAsync: CancellationToken -> Task<int>
    abstract Stop: unit -> unit


module LinuxCommandProcess =
    let Start (command: string, directory: string) : ICommandProcess =
        if not (OperatingSystem.IsLinux()) then
            raise (PlatformNotSupportedException "The command host requires Linux.")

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

        let info =
            ProcessStartInfo(shell, WorkingDirectory = directory, UseShellExecute = false)

        info.ArgumentList.Add "-c"
        info.ArgumentList.Add command
        let owner = OwnedProcess.start info

        try
            owner.child.StandardInput.Close()

            { new ICommandProcess with
                member _.StandardOutput = owner.child.StandardOutput.BaseStream
                member _.StandardError = owner.child.StandardError.BaseStream
                member _.WaitForExitAsync(cancellation) = owner.completion.WaitAsync cancellation
                member _.Stop() = owner.stop ()
                member _.Dispose() = owner.close () }
        with failure ->
            try
                owner.close ()
            with cleanup ->
                raise (AggregateException("Command startup and cleanup failed.", [| failure; cleanup |]))

            reraise ()


/// Starts an owned command with EOF input, separate output pipes, and no terminal.
type CommandProcess =
    static member Start(command: string, directory: string) : ICommandProcess =
        if OperatingSystem.IsWindows() then
            let owner = WindowsCommandProcess.Start(command, directory)

            { new ICommandProcess with
                member _.StandardOutput = owner.StandardOutput
                member _.StandardError = owner.StandardError
                member _.WaitForExitAsync(cancellation) = owner.WaitForExitAsync cancellation
                member _.Stop() = owner.Stop()
                member _.Dispose() = (owner :> IDisposable).Dispose() }
        else
            LinuxCommandProcess.Start(command, directory)
