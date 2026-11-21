namespace Galatea.App.Common

open System

/// Starts an owned command with EOF input, separate output pipes, and no terminal.
type CommandProcess =
    static member Start(command: string, directory: string) : ICommandProcess =
        if OperatingSystem.IsWindows() then
            WindowsCommandProcess.Start(command, directory)
        else
            LinuxCommandProcess.Start(command, directory)
