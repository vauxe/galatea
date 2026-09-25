namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

type ShellResult =
    { command: string
      directory: string
      output: string
      exitCode: int option
      interrupted: bool
      truncated: bool
      captured: bool
      problem: string option }

/// User commands belong to this client, never to the agent's tool executor.
type UserShell(command: string, directory: string, onOutput: string -> unit) =
    let gate = obj ()
    let output = StringBuilder()
    let mutable childProcess: Process option = None
    let mutable interrupted = false
    let mutable truncated = false
    let mutable bytes = 0
    let mutable grouped = false
    let mutable signalFailure: string option = None
    let maximumBytes = 262144

    let signal name =
        try
            match childProcess with
            | Some child ->
                if grouped then
                    let info = ProcessStartInfo("/bin/kill")
                    info.ArgumentList.Add name
                    info.ArgumentList.Add "--"
                    info.ArgumentList.Add("-" + string child.Id)
                    info.UseShellExecute <- false
                    info.RedirectStandardOutput <- true
                    info.RedirectStandardError <- true
                    use sender = new Process(StartInfo = info)

                    if not (sender.Start()) then
                        invalidOp "Cannot signal the user command."

                    if not (sender.WaitForExit 2000) then
                        sender.Kill(true)
                        invalidOp "Timed out signalling the user command."

                    if sender.ExitCode <> 0 && not child.HasExited then
                        child.Kill(true)
                        invalidOp "Could not signal the user command group."
                elif not child.HasExited then
                    child.Kill(true)
            | _ -> ()
        with error ->
            signalFailure <- Some error.Message

    member _.Interrupt() =
        interrupted <- true
        signal "-INT"

    member _.Stop() =
        interrupted <- true
        signal "-KILL"

    member _.Run(cancellation: CancellationToken) =
        task {
            let mutable exitCode = None
            let mutable problem = None

            try
                if not (Path.IsPathFullyQualified directory && Directory.Exists directory) then
                    invalidOp "Choose an existing local directory before running a command."

                let shell =
                    if OperatingSystem.IsWindows() then
                        Environment.GetEnvironmentVariable "COMSPEC"
                        |> Option.ofObj
                        |> Option.defaultValue "cmd.exe"
                    else
                        Environment.GetEnvironmentVariable "SHELL"
                        |> Option.ofObj
                        |> Option.filter (fun path -> Path.IsPathFullyQualified path && File.Exists path)
                        |> Option.defaultValue "/bin/sh"

                grouped <- not (OperatingSystem.IsWindows()) && File.Exists "/usr/bin/setsid"
                let info = ProcessStartInfo(if grouped then "/usr/bin/setsid" else shell)

                if grouped then
                    info.ArgumentList.Add shell

                info.ArgumentList.Add(if OperatingSystem.IsWindows() then "/c" else "-c")
                info.ArgumentList.Add command
                info.WorkingDirectory <- directory
                info.UseShellExecute <- false
                info.RedirectStandardInput <- true
                info.RedirectStandardOutput <- true
                info.RedirectStandardError <- true
                info.CreateNoWindow <- true
                use child = new Process(StartInfo = info)

                if not (child.Start()) then
                    invalidOp "Cannot start the user shell."

                childProcess <- Some child
                child.StandardInput.Close()

                use _registration =
                    cancellation.Register(fun () ->
                        interrupted <- true
                        signal "-KILL")

                if interrupted then
                    signal "-KILL"

                let append (text: string) =
                    lock gate (fun () ->
                        let accepted = StringBuilder()

                        for rune in text.EnumerateRunes() do
                            if not truncated then
                                let size = rune.Utf8SequenceLength

                                if bytes + size <= maximumBytes then
                                    bytes <- bytes + size
                                    accepted.Append(rune.ToString()) |> ignore
                                else
                                    truncated <- true

                        if accepted.Length > 0 then
                            let value = accepted.ToString()
                            output.Append value |> ignore
                            onOutput value)

                let read (reader: StreamReader) =
                    task {
                        let buffer = Array.zeroCreate<char> 2048
                        let mutable doneReading = false
                        let mutable pending = ""

                        while not doneReading do
                            let! count = reader.ReadAsync(buffer.AsMemory())

                            if count = 0 then
                                doneReading <- true
                            else
                                let text = pending + String(buffer, 0, count)

                                if Char.IsHighSurrogate text[text.Length - 1] then
                                    pending <- text.Substring(text.Length - 1)

                                    if text.Length > 1 then
                                        append (text.Substring(0, text.Length - 1))
                                else
                                    pending <- ""
                                    append text

                        if pending <> "" then
                            append "\uFFFD"
                    }

                let stdout = read child.StandardOutput
                let stderr = read child.StandardError
                let reading = Task.WhenAll(stdout, stderr)
                let exiting = child.WaitForExitAsync()
                let mutable pending: Task list = [ stdout; stderr ]

                while not exiting.IsCompleted && not pending.IsEmpty do
                    let! finished = Task.WhenAny(Array.ofList (exiting :: pending))

                    if finished.IsFaulted then
                        signal "-KILL"

                    pending <-
                        pending
                        |> List.filter (fun item -> not (Object.ReferenceEquals(item, finished)))

                do! exiting

                if grouped then
                    signal "-KILL"

                let! completed = Task.WhenAny(reading, Task.Delay 2000)

                if not (Object.ReferenceEquals(completed, reading)) then
                    child.StandardOutput.Close()
                    child.StandardError.Close()
                    problem <- Some "A child kept the user shell output open after the command exited."
                else
                    let! _ = reading
                    ()

                exitCode <- Some child.ExitCode
                // A command may leave children holding its output pipes; clients own them too.
                childProcess <- None
            with error ->
                signal "-KILL"
                problem <- Some error.Message
                childProcess <- None

            if problem.IsNone then
                problem <- signalFailure

            return
                { command = command
                  directory = directory
                  output = output.ToString()
                  exitCode = exitCode
                  interrupted = interrupted
                  truncated = truncated
                  captured = true
                  problem = problem }
        }

    interface IDisposable with
        member this.Dispose() = this.Stop()
