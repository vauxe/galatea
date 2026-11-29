module internal TestProcess

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open System.Runtime.InteropServices

type Running =
    { child: Process
      completion: Task<int>
      stop: unit -> unit
      close: unit -> unit }

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

let private setsid () =
    if OperatingSystem.IsLinux() then
        let paths =
            Environment.GetEnvironmentVariable "PATH"
            |> Option.ofObj
            |> Option.defaultValue ""

        "/usr/bin/setsid"
        :: (paths.Split Path.PathSeparator
            |> Array.map (fun path -> Path.Combine(path, "setsid"))
            |> Array.toList)
        |> List.tryFind (fun path ->
            File.Exists path
            && not (Directory.Exists path)
            && (File.GetUnixFileMode path
                &&& (UnixFileMode.UserExecute
                     ||| UnixFileMode.GroupExecute
                     ||| UnixFileMode.OtherExecute))
               <> enum<UnixFileMode> 0)
    else
        None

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

    let stop () =
        try
            match group with
            | Some _ ->
                if kill (-groupId, 9) <> 0 then
                    let error = Marshal.GetLastPInvokeError()

                    if error <> 3 then
                        raise (System.ComponentModel.Win32Exception error)
                    elif not child.HasExited then
                        child.Kill true
            | None when not child.HasExited -> child.Kill true
            | None -> ()
        with :? InvalidOperationException when child.HasExited ->
            ()

    { child = child
      completion = completion
      stop = stop
      close =
        fun () ->
            try
                stop ()
                child.WaitForExit(5000) |> ignore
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
