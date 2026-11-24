namespace Galatea.App.Tools

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks

type internal LaunchedCommand =
    { stdin: Stream
      stdout: Stream
      stop: unit -> unit
      completion: Task<Result<int, string>>
      release: unit -> unit }

module internal ShellProcess =
    let private startInfo (plan: CommandPlan) =
        let info = ProcessStartInfo()

        info.FileName <- "/bin/sh"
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

        plan.omitEnvironment
        |> Option.iter (fun excluded ->
            for name in info.Environment.Keys |> Seq.toArray do
                if not (ExecutionEnvironment.keepEnvironment excluded name) then
                    info.Environment.Remove name |> ignore)

        info

    let launch (plan: CommandPlan) : LaunchedCommand =
        let info = startInfo plan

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

        let stop () =
            try
                if not child.HasExited then
                    child.Kill true
            with :? InvalidOperationException when child.HasExited ->
                ()

        { stdin = child.StandardInput.BaseStream
          stdout = child.StandardOutput.BaseStream
          stop = stop
          completion = completion
          release =
            fun () ->
                try
                    stop ()
                finally
                    child.Dispose() }
