namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices

module internal HostProcess =
    [<DllImport("libc", SetLastError = true)>]
    extern int private setsid()

    [<DllImport("libc", SetLastError = true)>]
    extern int private dup2(int oldfd, int newfd)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private SetStdHandle(int kind, nativeint handle)

    let startInfo () =
        let executable =
            Environment.ProcessPath
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "Cannot locate the agent executable.")

        let info = ProcessStartInfo(executable)

        if String.Equals(Path.GetFileNameWithoutExtension executable, "dotnet", StringComparison.OrdinalIgnoreCase) then
            info.ArgumentList.Add(typeof<HostConfiguration>.Assembly.Location)

        info.ArgumentList.Add "serve"
        info.ArgumentList.Add "--idle-exit"
        info.ArgumentList.Add "--detach"
        info

    // Detach from the launching terminal and replace inherited pipes. The host
    // must not depend on a client draining its output or retaining its console.
    let detach directory =
        if not (OperatingSystem.IsWindows()) && setsid () < 0 then
            invalidOp "Cannot detach the backend from its terminal."

        Directory.CreateDirectory directory |> ignore

        let log =
            new FileStream(Path.Combine(directory, "host.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)

        let input =
            new FileStream(
                (if OperatingSystem.IsWindows() then "NUL" else "/dev/null"),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite
            )

        let redirect kind fd (file: FileStream) =
            let handle = file.SafeFileHandle.DangerousGetHandle()

            let success =
                if OperatingSystem.IsWindows() then
                    SetStdHandle(kind, handle)
                else
                    dup2 (int handle, fd) >= 0

            if not success then
                invalidOp "Cannot redirect backend console handles."

        redirect -10 0 input
        redirect -11 1 log
        redirect -12 2 log
        let writer = new StreamWriter(log, Text.UTF8Encoding(false), 4096, true)
        writer.AutoFlush <- true
        Console.SetOut writer
        Console.SetError writer

        { new IDisposable with
            member _.Dispose() =
                writer.Dispose()
                input.Dispose()
                log.Dispose() }
