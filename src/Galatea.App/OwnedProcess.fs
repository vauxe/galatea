namespace Galatea.App

open System
open System.Buffers.Binary
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Threading
open System.Text
open System.Threading.Tasks

/// Standard streams belong to the command; a separate local pipe controls its owner.
module internal OwnedProcess =
    let private argument = "--owned-process"
    let private options = PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
    let private timeout = TimeSpan.FromSeconds 5.0

    let private observe (work: Task) =
        work.ContinueWith((fun (finished: Task) -> finished.Exception |> ignore), TaskContinuationOptions.OnlyOnFaulted)
        |> ignore

    let private clearChildren (command: Process option) =
        task {
            let elapsed = Stopwatch.StartNew()
            let mutable finished = false

            while not finished && elapsed.Elapsed < TimeSpan.FromSeconds 4.0 do
                LinuxChildProcesses.signalAll 9

                finished <-
                    match command with
                    | Some child -> child.HasExited && not (LinuxChildProcesses.hasDescendants child)
                    | None -> not (LinuxChildProcesses.hasChildren ())

                if not finished then
                    do! Task.Delay 20

            return finished
        }

    let private runHelper pipeName command arguments =
        task {
            use control = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, options)

            use child =
                new Process(StartInfo = ProcessStartInfo(command, UseShellExecute = false))

            arguments |> List.iter child.StartInfo.ArgumentList.Add
            let mutable observationed = false
            let mutable status = 0
            let mutable exitCode = 137
            let mutable detail = ""

            try
                use startup = new CancellationTokenSource(timeout)
                do! control.ConnectAsync startup.Token
                LinuxChildProcesses.enable ()
                let request = Array.zeroCreate<byte> 1
                do! control.ReadExactlyAsync(request.AsMemory(), startup.Token)

                if request[0] = 1uy then
                    let stopping = control.ReadAsync((Array.zeroCreate<byte> 1).AsMemory()).AsTask()
                    observe stopping

                    if not stopping.IsCompleted then
                        observationed <- true

                        if not (LinuxChildProcesses.startCommand child) then
                            invalidOp "Owned command did not start."


                        while not child.HasExited && not stopping.IsCompleted do
                            // Reap adopted exits while the command is alive; zombie PIDs must not look like live work.
                            LinuxChildProcesses.hasDescendants child |> ignore
                            do! Task.Delay 20

                        let! cleared = clearChildren (Some child)

                        if cleared then
                            exitCode <- child.ExitCode
                        else
                            status <- 1
                            detail <- "Owned process cleanup did not finish; effects remain unknown."
                elif request[0] <> 0uy then
                    invalidOp "Unknown process-owner request."
            // Process-owner boundary: any failure becomes the status and detail reported to the host.
            with failure ->
                status <- if observationed then 2 else 3
                detail <- failure.Message

                if observationed then
                    try
                        let managed =
                            try
                                child.Id |> ignore
                                Some child
                            // Process.Id throws InvalidOperationException when the process never started.
                            with :? InvalidOperationException ->
                                None

                        let! _ = clearChildren managed
                        ()
                    with _ ->
                        // Best-effort cleanup; the original failure is already reported.
                        ()

            try
                use deadline = new CancellationTokenSource(timeout)
                let bytes = Encoding.UTF8.GetBytes(detail.Substring(0, min detail.Length 1024))
                let reply = Array.zeroCreate<byte> (12 + bytes.Length)
                BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(0, 4), status)
                BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(4, 4), exitCode)
                BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(8, 4), bytes.Length)
                bytes.CopyTo(reply, 12)
                do! control.WriteAsync(reply.AsMemory(), deadline.Token)
            with _ ->
                () // The host may have died; cleanup still ran before reporting.

            return if status = 0 then 0 else 2
        }

    let tryRun (arguments: string array) =
        if arguments.Length >= 4 && arguments[0] = argument && arguments[2] = "--" then
            Some(
                runHelper arguments[1] arguments[3] (arguments |> Array.skip 4 |> List.ofArray)
                |> fun work -> work.GetAwaiter().GetResult()
            )
        else
            None

    type Owner =
        { child: Process
          completion: Task<int>
          stop: unit -> unit
          close: unit -> unit }

    let startWithHelper argument expectedExit (command: ProcessStartInfo) =
        if command.UseShellExecute || not (String.IsNullOrEmpty command.Arguments) then
            invalidArg (nameof command) "Owned processes require direct execution with ArgumentList."

        let name = "galatea-process-" + Guid.NewGuid().ToString("N")

        // macOS's per-user temp directory can exceed the Unix socket path limit before tests start.
        let name =
            if OperatingSystem.IsMacOS() then
                Path.Combine("/private/tmp", name)
            else
                name

        let control =
            new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options)

        let startup = new CancellationTokenSource(timeout)

        let stopping =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let info =
            HelperProcess.startInfo ([ argument; name; "--"; command.FileName ] @ List.ofSeq command.ArgumentList)

        info.WorkingDirectory <- command.WorkingDirectory
        info.Environment.Clear()

        for pair in command.Environment do
            info.Environment[pair.Key] <- pair.Value

        let child = new Process(StartInfo = info)

        try
            if not (child.Start()) then
                invalidOp "Process owner did not start."
        with _ ->
            control.Dispose()
            startup.Dispose()
            child.Dispose()
            reraise ()

        let stop () =
            stopping.TrySetResult() |> ignore

            try
                startup.CancelAsync() |> observe
            with :? ObjectDisposedException ->
                ()

        let completion =
            task {
                let mutable authorized = false

                try
                    try
                        do! control.WaitForConnectionAsync startup.Token
                        // One writer orders start before stop. No command can start before this byte.
                        let start = if stopping.Task.IsCompleted then 0uy else 1uy
                        authorized <- start = 1uy
                        do! control.WriteAsync([| start |].AsMemory())

                        let stopWrite =
                            task {
                                do! stopping.Task

                                try
                                    do! control.WriteAsync([| 0uy |].AsMemory())
                                with
                                | :? IOException
                                | :? ObjectDisposedException -> ()
                            }

                        observe stopWrite
                        let reply = Array.zeroCreate<byte> 12
                        do! control.ReadExactlyAsync(reply.AsMemory())
                        let size = BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(8, 4))

                        if size < 0 || size > 4096 then
                            raise (InvalidDataException "Invalid process-owner result size.")

                        let detail = Array.zeroCreate<byte> size
                        do! control.ReadExactlyAsync(detail.AsMemory())
                        do! child.WaitForExitAsync().WaitAsync(timeout)
                        let status = BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(0, 4))

                        if status <> 0 || expectedExit |> Option.exists ((<>) child.ExitCode) then
                            let prefix =
                                if status = 3 then
                                    "Owned process startup failed: "
                                else
                                    "Owned process failed; effects may be unknown: "

                            raise (IOException(prefix + Encoding.UTF8.GetString detail))

                        return BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(4, 4))

                    with failure ->
                        control.Dispose() // EOF also stops a helper after a partial startup write.

                        if not authorized && not child.HasExited then
                            child.Kill()

                        try
                            do! child.WaitForExitAsync().WaitAsync(timeout)
                        with cleanup ->
                            raise (AggregateException("Process owner failed and did not exit.", [| failure; cleanup |]))

                        if
                            not authorized
                            && stopping.Task.IsCompleted
                            && failure :? OperationCanceledException
                        then
                            return 137
                        else
                            return raise failure
                finally
                    stopping.TrySetResult() |> ignore
                    startup.Dispose()
                    control.Dispose()
            }

        observe completion

        let close =
            lazy
                (stop ()

                 try
                     completion.WaitAsync(timeout).GetAwaiter().GetResult() |> ignore
                 finally
                     control.Dispose()

                     if completion.IsCompleted then
                         child.Dispose()
                     else
                         completion.ContinueWith((fun (_: Task<int>) -> child.Dispose()), TaskScheduler.Default)
                         |> observe)

        { child = child
          completion = completion
          stop = stop
          close = fun () -> close.Value }

    let start command =
        if not (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()) then
            raise (PlatformNotSupportedException "This process owner requires Linux.")

        startWithHelper argument (Some 0) command
