namespace Galatea.Terminal

open System
open System.Diagnostics
open System.IO
open Galatea.App

/// A local command shares the process owner used by other host resources.
module UnixCommandProcess =
    let Start (command: string, directory: string) : ICommandProcess =
        if not (OperatingSystem.IsLinux()) then
            raise (PlatformNotSupportedException "The Unix command host currently supports Linux only.")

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
