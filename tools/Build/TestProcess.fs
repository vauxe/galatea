module internal TestProcess

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open System.Runtime.InteropServices
open Galatea.App.Common

[<NoEquality; NoComparison>]
type Running =
    {
        Child: Process
        Completion: Task<int>
        Stop: unit -> unit
        Close: unit -> Task<unit>
    }

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

let findSetsidOnPath workingDirectory (path: string) =
    path.Split Path.PathSeparator
    |> Seq.filter (String.IsNullOrWhiteSpace >> not)
    |> Seq.map (fun directory -> Path.GetFullPath(Path.Combine(directory, "setsid"), workingDirectory))
    |> Seq.tryFind HostFilePath.linuxExecutable

let setsid () =
    if not (OperatingSystem.IsLinux()) then
        None
    elif HostFilePath.linuxExecutable "/usr/bin/setsid" then
        Some "/usr/bin/setsid"
    else
        let path =
            Environment.GetEnvironmentVariable "PATH"
            |> Option.ofObj
            |> Option.defaultValue ""

        findSetsidOnPath (Directory.GetCurrentDirectory()) path

let start (info: ProcessStartInfo) =
    info.UseShellExecute <- false
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    let group = setsid ()

    match group with
    | Some launcher ->
        let command = info.FileName
        info.FileName <- launcher

        if info.ArgumentList.Count > 0 then
            info.ArgumentList.Insert(0, command)
        else
            info.Arguments <- "\"" + command.Replace("\"", "\\\"") + "\" " + info.Arguments
    | None -> ()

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

    let groupId = child.Id

    let killChild () =
        try
            child.Kill true
        with :? InvalidOperationException when child.HasExited ->
            ()

    let stop () =
        match group with
        | Some _ ->
            if kill (-groupId, 9) <> 0 then
                let error = Marshal.GetLastPInvokeError()

                if error <> 3 then
                    raise (System.ComponentModel.Win32Exception error)
                elif not child.HasExited then
                    killChild ()
        | None when not child.HasExited -> killChild ()
        | None -> ()

    {
        Child = child
        Completion = completion
        Stop = stop
        Close =
            fun () ->
                task {
                    try
                        stop ()

                        try
                            let! _ = completion.WaitAsync(TimeSpan.FromSeconds 5.)
                            ()
                        with :? TimeoutException ->
                            ()
                    finally
                        child.Dispose()
                }
    }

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
