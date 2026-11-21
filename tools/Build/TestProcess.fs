module internal TestProcess

open System
open System.Buffers.Binary
open System.Diagnostics
open System.IO.Pipes
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Microsoft.Win32.SafeHandles

module private Unix =
    [<DllImport("libc", EntryPoint = "setsid", SetLastError = true)>]
    extern int createSession()

    [<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
    extern int signal(int pid, int value)

// Only this dedicated helper joins the scope. The build and parallel fixtures stay outside it.
let private contain () =
    if OperatingSystem.IsWindows() then
        let job = new SafeFileHandle(WindowsProcessJob.create (), true)

        try
            use current = Process.GetCurrentProcess()
            WindowsProcessJob.assign (job.DangerousGetHandle()) current.Handle
            job :> IDisposable
        with _ ->
            job.Dispose()
            reraise ()
    elif OperatingSystem.IsMacOS() then
        if Unix.createSession () < 0 then
            raise (System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()))

        { new IDisposable with
            member _.Dispose() =
                // The group leader is still alive, so its identity cannot be reused.
                if Unix.signal (-Environment.ProcessId, 9) < 0 then
                    Environment.FailFast("Could not terminate the test process group.") }
    else
        raise (PlatformNotSupportedException "Test process ownership requires Linux, Windows, or macOS.")

let private runHelper pipe command arguments =
    task {
        use control =
            new NamedPipeClientStream(
                ".",
                pipe,
                PipeDirection.InOut,
                PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
            )

        use startup = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        do! control.ConnectAsync startup.Token
        use _scope = contain ()
        let request = Array.zeroCreate<byte> 1
        do! control.ReadExactlyAsync(request.AsMemory(), startup.Token)
        let mutable code = 137
        let mutable status = 0

        try
            if request[0] = 1uy then
                let stopping = control.ReadAsync((Array.zeroCreate<byte> 1).AsMemory()).AsTask()

                if not stopping.IsCompleted then
                    use child =
                        new Process(StartInfo = ProcessStartInfo(command, UseShellExecute = false))

                    arguments |> List.iter child.StartInfo.ArgumentList.Add

                    if not (child.Start()) then
                        invalidOp "Test command did not start."

                    let finished = child.WaitForExitAsync()
                    let! _ = Task.WhenAny(finished, stopping)
                    code <- if child.HasExited then child.ExitCode else 137
            elif request[0] <> 0uy then
                invalidOp "Unknown test process-owner request."
        with error ->
            eprintfn "Test process owner failed: %s" error.Message
            status <- 2

        try
            // Report the command status separately: closing the scope also terminates this helper.
            let reply = Array.zeroCreate<byte> 12
            BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(0, 4), status)
            BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(4, 4), code)
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
            do! control.WriteAsync(reply.AsMemory(), deadline.Token)
        with _ ->
            () // Parent loss still closes the scope.

        return 0
    }

let tryRun (argv: string array) =
    if argv.Length >= 4 && argv[0] = "--test-process" && argv[2] = "--" then
        Some(
            runHelper argv[1] argv[3] (argv |> Array.skip 4 |> Array.toList)
            |> _.GetAwaiter().GetResult()
        )
    else
        OwnedProcess.tryRun argv

let start info =
    if OperatingSystem.IsLinux() then
        OwnedProcess.start info
    else
        let expectedExit = if OperatingSystem.IsMacOS() then Some 137 else None
        OwnedProcess.startWithHelper "--test-process" expectedExit info
