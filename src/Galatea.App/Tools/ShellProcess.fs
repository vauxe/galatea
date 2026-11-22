namespace Galatea.App.Tools

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Galatea.App.Common

type internal LaunchedCommand =
    { stdin: Stream
      stdout: Stream
      stderr: Stream
      stop: unit -> unit
      completion: Task<Result<int, string>>
      release: unit -> unit }

module internal ShellProcess =
    let private linux = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()

    let private startInfo (plan: CommandPlan) =
        let info = ProcessStartInfo()

        if OperatingSystem.IsWindows() then
            info.FileName <- plan.program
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
        info.RedirectStandardError <- OperatingSystem.IsWindows()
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
              stderr = Stream.Null
              stop = owner.stop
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
              stderr =
                if info.RedirectStandardError then
                    child.StandardError.BaseStream
                else
                    Stream.Null
              stop = fun () -> child.Kill true
              completion = completion
              release = child.Dispose }
