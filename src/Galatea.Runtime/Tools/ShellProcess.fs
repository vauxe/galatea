namespace Galatea.App.Tools

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Galatea.App.Common

[<NoEquality; NoComparison>]
type internal LaunchedCommand =
    {
        stdin: Stream
        stdout: Stream
        stop: unit -> unit
        completion: Task<Result<int, string>>
        release: unit -> unit
    }

module internal ShellProcess =
    let private startInfo (plan: CommandPlan) =
        let info = ProcessStartInfo()

        match plan.setsid with
        | Some launcher ->
            info.FileName <- launcher
            info.ArgumentList.Add "--"
            info.ArgumentList.Add "/bin/sh"
        | None -> info.FileName <- "/bin/sh"

        info.ArgumentList.Add "-c"

        info.ArgumentList.Add(
            if plan.seccomp.IsSome then
                "exec \"$@\" 3<&0 </dev/null 2>&1"
            else
                "exec \"$@\" 2>&1"
        )

        info.ArgumentList.Add "galatea-shell"

        info.ArgumentList.Add plan.program

        plan.arguments |> List.iter info.ArgumentList.Add
        info.WorkingDirectory <- plan.hostWorkingDirectory
        info.UseShellExecute <- false
        info.CreateNoWindow <- true
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true

        plan.keepEnvironment
        |> Option.iter (fun keep ->
            for name in info.Environment.Keys |> Seq.toArray do
                if not (keep name) then
                    info.Environment.Remove name |> ignore)

        for name, value in plan.additionalEnvironment do
            info.Environment[name] <- value

        info

    let launch (plan: CommandPlan) : LaunchedCommand =
        let info = startInfo plan

        let child, input =
            CommandProcess.StartPrepared(info, plan.setsid.IsSome, "shell command did not start")

        let completion =
            task {
                try
                    let! code = child.WaitForExitAsync Threading.CancellationToken.None
                    return Ok code
                // boundary: The completion task carries any process wait failure as its error value.
                with failure ->
                    return Error failure.Message
            }

        {
            stdin = input
            stdout = child.StandardOutput
            stop = child.Stop
            completion = completion
            release = child.Dispose
        }
