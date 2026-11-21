namespace Galatea.App.Tools

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Collections.Generic
open Galatea.App.Common

/// A session handle derives from the launching Call, so a retry of that Call finds the same handle.
type internal LaunchedCommand =
    { stdin: Stream
      stdout: Stream
      stderr: Stream
      stop: unit -> unit
      exited: unit -> bool
      completion: Task<Result<int, string>>
      release: unit -> unit }

module internal ShellProcess =
    let private linux = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()

    let private startInfo (plan: CommandPlan) =
        let info = ProcessStartInfo()

        if OperatingSystem.IsWindows() then
            info.FileName <- plan.program
        else
            if linux then
                info.FileName <- "/usr/bin/setsid"
                info.ArgumentList.Add "/bin/sh"
            else
                info.FileName <- "/bin/sh"

            info.ArgumentList.Add "-c"
            info.ArgumentList.Add "exec \"$@\" 2>&1"
            info.ArgumentList.Add "galatea-shell"
            info.ArgumentList.Add plan.program

        plan.arguments |> List.iter info.ArgumentList.Add
        info.WorkingDirectory <- plan.hostWorkingDirectory
        info.UseShellExecute <- false
        info.CreateNoWindow <- true
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info

    let launch (plan: CommandPlan) : LaunchedCommand =
        let info = startInfo plan

        if linux then
            let owner = OwnedProcess.start info

            let completion =
                task {
                    try
                        let! code = owner.completion
                        return Ok code
                    // boundary: The completion task carries any owned-process wait failure as its error value.
                    with failure ->
                        return Error failure.Message
                }

            { stdin = owner.child.StandardInput.BaseStream
              stdout = owner.child.StandardOutput.BaseStream
              stderr = owner.child.StandardError.BaseStream
              stop = owner.stop
              exited = fun () -> completion.IsCompleted
              completion = completion
              release = owner.close }
        else
            let child = new Process(StartInfo = info)

            try
                if not (child.Start()) then
                    raise (IOException "shell command did not start")
            with _ ->
                child.Dispose()
                reraise ()

            let completion =
                task {
                    try
                        do! child.WaitForExitAsync()
                        return Ok child.ExitCode
                    // boundary: The completion task carries any process wait failure as its error value.
                    with failure ->
                        return Error failure.Message
                }

            { stdin = child.StandardInput.BaseStream
              stdout = child.StandardOutput.BaseStream
              stderr = child.StandardError.BaseStream
              stop = fun () -> child.Kill true
              exited = fun () -> completion.IsCompleted
              completion = completion
              release = child.Dispose }
