namespace Galatea.Tui

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Terminal

module ShellOutput =
    let format stdout stderr =
        if stderr = "" then stdout
        elif stdout = "" then "stderr:\n" + stderr
        else "stdout:\n" + stdout + "\nstderr:\n" + stderr

type ShellResult =
    { command: string
      directory: string
      stdout: string
      stderr: string
      exitCode: int option
      interrupted: bool
      truncated: bool
      captured: bool
      screenOmitted: bool
      partial: bool
      problem: string option }

    member this.output = ShellOutput.format this.stdout this.stderr

/// A client-owned noninteractive command. Pipes never borrow the UI terminal.
type UserShell(command: string, directory: string, onOutput: string -> Task<unit>) =
    let gate = obj ()
    let mutable childProcess: ICommandProcess option = None
    let mutable interrupted = false

    member _.Stop() =
        lock gate (fun () ->
            interrupted <- true
            childProcess |> Option.iter _.Stop())

    member this.Interrupt() = this.Stop()

    member this.Run(cancellation: CancellationToken) =
        task {
            let stdout = TerminalOutputCapture(maximumBytes = 131072)
            let stderr = TerminalOutputCapture(maximumBytes = 131072)
            let outputGate = obj ()
            let mutable exitCode = None
            let mutable problem = None
            let mutable started = false
            let mutable dirty = false
            let mutable nextPreview = 0L
            let mutable lastPreview = ""

            let publish force =
                task {
                    let changed =
                        lock outputGate (fun () ->
                            let now = Environment.TickCount64

                            if force || (dirty && now >= nextPreview) then
                                dirty <- false
                                nextPreview <- now + 100L
                                let text = ShellOutput.format stdout.Text stderr.Text

                                if text <> lastPreview then
                                    lastPreview <- text
                                    Some text
                                else
                                    None
                            else
                                None)

                    match changed with
                    | Some text -> do! onOutput text
                    | None -> ()
                }

            try
                cancellation.ThrowIfCancellationRequested()

                if not (Path.IsPathFullyQualified directory && Directory.Exists directory) then
                    invalidOp "Choose an existing local directory before running a command."

                use child =
                    lock gate (fun () ->
                        if interrupted then
                            raise (OperationCanceledException())

                        let child = CommandProcess.Start(command, directory)
                        childProcess <- Some child
                        child)

                started <- true
                use _cancel = cancellation.Register(fun () -> this.Stop())
                use io = new CancellationTokenSource()

                let read (stream: Stream) (capture: TerminalOutputCapture) =
                    task {
                        let buffer = Array.zeroCreate<byte> 8192
                        let mutable finished = false

                        while not finished do
                            let! count = stream.ReadAsync(buffer.AsMemory(), io.Token)

                            if count = 0 then
                                finished <- true
                            else
                                lock outputGate (fun () ->
                                    if not capture.Truncated then
                                        capture.Feed(ReadOnlyMemory(buffer, 0, count))
                                        dirty <- true)

                        lock outputGate (fun () ->
                            capture.Complete() |> ignore
                            dirty <- true)
                    }

                let outReading = read child.StandardOutput stdout
                let errReading = read child.StandardError stderr
                let reading = Task.WhenAll(outReading :> Task, errReading :> Task)

                let preview =
                    task {
                        use timer = new PeriodicTimer(TimeSpan.FromMilliseconds 100.)
                        let mutable active = true

                        while active do
                            let! next = timer.WaitForNextTickAsync(io.Token)
                            active <- next

                            if next then
                                do! publish false
                    }

                let exiting = child.WaitForExitAsync CancellationToken.None

                try
                    let mutable pending = [ outReading :> Task; errReading :> Task; preview :> Task ]

                    while not exiting.IsCompleted && not pending.IsEmpty do
                        let! finished = Task.WhenAny(Array.ofList ((exiting :> Task) :: pending))

                        if finished.IsFaulted then
                            do! finished

                        pending <- pending |> List.filter (fun work -> not (obj.ReferenceEquals(work, finished)))

                    let! code = exiting
                    exitCode <- Some code
                    let! drained = Task.WhenAny(reading, Task.Delay 2000)

                    if obj.ReferenceEquals(drained, reading) then
                        do! reading
                    else
                        problem <- Some "Command output remained open after exit; capture is incomplete."
                with error ->
                    problem <- Some error.Message

                child.Stop()
                io.Cancel()

                for work in [ outReading :> Task; errReading :> Task; preview :> Task; exiting :> Task ] do
                    try
                        do! work
                    with
                    | :? OperationCanceledException -> ()
                    | error ->
                        if problem.IsNone then
                            problem <- Some error.Message

                lock gate (fun () -> childProcess <- None)
                do! publish true
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested || interrupted ->
                interrupted <- true
            | error -> problem <- Some error.Message

            lock gate (fun () -> childProcess <- None)

            return
                { command = command
                  directory = directory
                  stdout = stdout.Complete()
                  stderr = stderr.Complete()
                  exitCode = exitCode
                  interrupted = interrupted
                  truncated = stdout.Truncated || stderr.Truncated
                  captured = started
                  screenOmitted = stdout.ScreenOmitted || stderr.ScreenOmitted
                  partial = stdout.Partial || stderr.Partial || (started && problem.IsSome)
                  problem = problem }
        }

    interface IDisposable with
        member this.Dispose() = this.Stop()
