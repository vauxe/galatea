namespace Galatea.Tui

open System
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Terminal
open Galatea.App.Common

module ShellOutput =
    let format stdout stderr =
        if stderr = "" then stdout
        elif stdout = "" then "stderr:\n" + stderr
        else "stdout:\n" + stdout + "\nstderr:\n" + stderr

type ShellResult =
    {
        command: string
        directory: string
        stdout: string
        stderr: string
        exitCode: int option
        interrupted: bool
        truncated: bool
        captured: bool
        screenOmitted: bool
        partial: bool
        problem: string option
    }

    member this.output = ShellOutput.format this.stdout this.stderr

[<RequireQualifiedAccess>]
type private ShellCaptureUpdate =
    | Output
    | Tick

/// Each pipe owns its decoder. One consumer owns combined previews.
module private ShellCapture =
    let read
        (stream: Stream)
        captureGate
        (capture: TerminalOutputCapture)
        (writer: ChannelWriter<ShellCaptureUpdate>)
        cancellation
        =
        task {
            let buffer = Array.zeroCreate<byte> 8192
            let mutable finished = false

            while not finished do
                let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)

                if count = 0 then
                    finished <- true
                elif not capture.Truncated then
                    lock captureGate (fun () -> capture.Feed(ReadOnlyMemory(buffer, 0, count)))
                    do! writer.WriteAsync(ShellCaptureUpdate.Output, cancellation)

            lock captureGate (fun () -> capture.Complete() |> ignore)
            do! writer.WriteAsync(ShellCaptureUpdate.Output, cancellation)
        }

    let clock (writer: ChannelWriter<ShellCaptureUpdate>) cancellation =
        task {
            use timer = new PeriodicTimer(TimeSpan.FromMilliseconds 100.)

            try
                let mutable active = true

                while active do
                    let! next = timer.WaitForNextTickAsync(cancellation)
                    active <- next

                    if next then
                        do! writer.WriteAsync(ShellCaptureUpdate.Tick, cancellation)
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
            | :? ChannelClosedException -> ()
        }

    let collect (reader: ChannelReader<ShellCaptureUpdate>) snapshot onOutput cancellation =
        task {
            let mutable dirty = false
            let mutable lastPreview = ""

            let publish force =
                task {
                    if force || dirty then
                        dirty <- false
                        let text = snapshot ()

                        if text <> lastPreview then
                            lastPreview <- text
                            do! onOutput text
                }

            try
                let mutable active = true

                while active do
                    let! available = reader.WaitToReadAsync(cancellation)
                    active <- available

                    if available then
                        let mutable update = Unchecked.defaultof<ShellCaptureUpdate>

                        while reader.TryRead(&update) do
                            match update with
                            | ShellCaptureUpdate.Output -> dirty <- true
                            | ShellCaptureUpdate.Tick -> do! publish false
            with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                ()

            do! publish true
        }

/// A client-owned noninteractive command. Pipes never borrow the UI terminal.
type UserShell(command: string, directory: string, onOutput: string -> Task<unit>) =
    let stopSource = new CancellationTokenSource()
    let stopping = stopSource.Token

    member _.Stop() =
        try
            stopSource.Cancel()
        with :? ObjectDisposedException ->
            ()

    member this.Interrupt() = this.Stop()

    member this.Run(cancellation: CancellationToken) =
        task {
            let stdout = TerminalOutputCapture(maximumBytes = 131072)
            let stderr = TerminalOutputCapture(maximumBytes = 131072)
            let mutable exitCode = None
            let mutable problem = None
            let mutable started = false

            try
                cancellation.ThrowIfCancellationRequested()
                stopping.ThrowIfCancellationRequested()

                if not (Path.IsPathFullyQualified directory && Directory.Exists directory) then
                    problem <- Some "Choose an existing local directory before running a command."
                else
                    use child = CommandProcess.Start(command, directory)
                    started <- true
                    // Register also stops a process whose launch raced an earlier Stop.
                    use _stop = stopping.Register(fun () -> child.Stop())
                    use _cancel = cancellation.Register(fun () -> this.Stop())
                    use io = new CancellationTokenSource()
                    let options = BoundedChannelOptions 4
                    options.SingleReader <- true
                    options.SingleWriter <- false
                    options.FullMode <- BoundedChannelFullMode.Wait
                    let updates = Channel.CreateBounded<ShellCaptureUpdate> options

                    let stdoutGate, stderrGate = obj (), obj ()

                    let snapshot () =
                        ShellOutput.format
                            (lock stdoutGate (fun () -> stdout.Text))
                            (lock stderrGate (fun () -> stderr.Text))

                    let outReading =
                        ShellCapture.read child.StandardOutput stdoutGate stdout updates.Writer io.Token

                    let errReading =
                        ShellCapture.read child.StandardError stderrGate stderr updates.Writer io.Token

                    let reading = Task.WhenAll(outReading :> Task, errReading :> Task)

                    reading.ContinueWith(
                        (fun (completed: Task) ->
                            let error =
                                match completed.Exception with
                                | null -> null
                                | failure -> failure.InnerException

                            updates.Writer.TryComplete error |> ignore),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    )
                    |> ignore

                    let preview = ShellCapture.collect updates.Reader snapshot onOutput io.Token
                    let ticking = ShellCapture.clock updates.Writer io.Token
                    let exiting = child.WaitForExitAsync CancellationToken.None

                    try
                        let mutable pending =
                            [ outReading :> Task; errReading :> Task; preview :> Task; ticking :> Task ]

                        while not exiting.IsCompleted && not pending.IsEmpty do
                            let! finished = Task.WhenAny(Array.ofList ((exiting :> Task) :: pending))

                            if finished.IsFaulted then
                                do! finished

                            pending <- pending |> List.filter (fun work -> not (obj.ReferenceEquals(work, finished)))

                        let! code = exiting
                        exitCode <- Some code
                        let drained = Task.WhenAll(reading, preview :> Task)
                        let! completed = Task.WhenAny(drained, Task.Delay 2000)

                        if obj.ReferenceEquals(completed, drained) then
                            do! drained
                        else
                            problem <- Some "Command output remained open after exit; capture is incomplete."
                    // boundary: Command wait/drain records failure so child.Stop() and task joins still run.
                    with error ->
                        problem <- Some error.Message

                    child.Stop()
                    io.Cancel()

                    for work in
                        [
                            outReading :> Task
                            errReading :> Task
                            preview :> Task
                            ticking :> Task
                            exiting :> Task
                        ] do
                        try
                            do! work
                        with
                        | :? OperationCanceledException -> ()
                        // boundary: Joining owned pipe and timer tasks retains the first unexpected failure.
                        | error ->
                            if problem.IsNone then
                                problem <- Some error.Message
            with
            | :? OperationCanceledException when
                cancellation.IsCancellationRequested || stopping.IsCancellationRequested
                ->
                ()
            // boundary: User shell launch or supervision failure completes the command record with problem text.
            | error -> problem <- Some error.Message

            return
                {
                    command = command
                    directory = directory
                    stdout = stdout.Complete()
                    stderr = stderr.Complete()
                    exitCode = exitCode
                    interrupted = cancellation.IsCancellationRequested || stopping.IsCancellationRequested
                    truncated = stdout.Truncated || stderr.Truncated
                    captured = started
                    screenOmitted = stdout.ScreenOmitted || stderr.ScreenOmitted
                    partial = stdout.Partial || stderr.Partial || (started && problem.IsSome)
                    problem = problem
                }
        }

    interface IDisposable with
        member this.Dispose() =
            this.Stop()
            stopSource.Dispose()
