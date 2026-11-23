module internal TestProcess

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks

type Running =
    { child: Process
      completion: Task<int>
      stop: unit -> unit
      close: unit -> unit }

let start (info: ProcessStartInfo) =
    info.UseShellExecute <- false
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    let child = new Process(StartInfo = info)

    try
        if not (child.Start()) then
            raise (IOException "Test command did not start.")
    with _ ->
        child.Dispose()
        reraise ()

    let completion =
        task {
            do! child.WaitForExitAsync()
            return child.ExitCode
        }

    let stop () =
        try
            if not child.HasExited then
                child.Kill true
        with :? InvalidOperationException when child.HasExited ->
            ()

    { child = child
      completion = completion
      stop = stop
      close =
        fun () ->
            try
                stop ()
                completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ignore
            finally
                child.Dispose() }

let runCommand (workingDirectory: string) (fileName: string) (arguments: string list) =
    let info =
        ProcessStartInfo(fileName, WorkingDirectory = workingDirectory, UseShellExecute = false)

    for argument in arguments do
        info.ArgumentList.Add argument

    use child = new Process(StartInfo = info)

    if not (child.Start()) then
        raise (IOException $"Command '{fileName}' did not start.")

    child.WaitForExit()

    if child.ExitCode <> 0 then
        failwithf "Command '%s %s' failed with exit code %d." fileName (String.concat " " arguments) child.ExitCode
