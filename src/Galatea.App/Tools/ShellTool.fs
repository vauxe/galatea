namespace Galatea.App.Tools

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Where `shell` commands run. Permissions are decided by the core before a command starts.
[<RequireQualifiedAccess>]
type ShellBackend =
    /// `bash -c` on the host (`/bin/sh` without bash); Windows uses the platform command shell.
    | Host
    /// `docker exec` in an activated Docker Sandbox.
    | DockerSandbox of DockerSandboxBinding

/// A started command whose process tree the owner can stop.
type internal ShellProcessHandle =
    {
        stdout: Stream
        stderr: Stream
        stop: unit -> unit
        completion: Task<Result<int, string>>
        release: unit -> unit
        /// Whether stopping the local process ends the command. A sandbox command may outlive its client.
        conclusive: bool
    }

/// Combined command output, written through as it arrives and retained with a bounded head and tail.
type internal ShellCapture(limit: int, write: string -> unit) =
    let gate = obj ()
    let head = StringBuilder()
    let tail = StringBuilder()
    let mutable omitted = 0L

    member _.Add(text: string) =
        lock gate (fun () ->
            write text
            let half = limit / 2
            let room = max 0 (half - head.Length)
            let leading = min room text.Length
            head.Append(text, 0, leading) |> ignore
            tail.Append(text, leading, text.Length - leading) |> ignore

            if tail.Length > half then
                let excess = tail.Length - half
                tail.Remove(0, excess) |> ignore
                omitted <- omitted + int64 excess)

    member _.Text =
        lock gate (fun () ->
            if omitted = 0L then
                head.ToString() + tail.ToString()
            else
                head.ToString()
                + $"\n[... %d{omitted} characters omitted; the task output file holds the full output ...]\n"
                + tail.ToString())

/// How a command ended, as observed by its owner.
[<RequireQualifiedAccess>]
type ShellEnd =
    | Exited of code: int
    /// The timeout stopped it. `conclusive` is false when only a local sandbox client was stopped.
    | TimedOut of timeoutMs: int * conclusive: bool
    /// The process owner failed; whether the command's effects completed is unknown.
    | OwnerFailed of reason: string

/// Whether every byte of output reached the capture.
[<RequireQualifiedAccess>]
type ShellCaptureEnd =
    | Complete
    | PipeHeldOpen
    | Failed of reason: string

module ShellTool =
    /// Retained characters of combined output; the task output file holds all of it.
    [<Literal>]
    let private capturedCharacters = 1_000_000

    let private linux = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()

    /// A command and its optional hard time bound; without one it runs until it ends or is stopped.
    type internal Request =
        { command: string
          timeoutMs: int option }

    // ---- pure core ----

    let internal parse arguments =
        result {
            let! root = ToolJson.parseObject [ "command"; "timeout_ms"; "description" ] arguments
            let! command = ToolJson.requiredString root "command"
            let! _ = ToolJson.optionalString root "description"
            let! timeout = ToolJson.optionalInt root "timeout_ms" 1 Int32.MaxValue
            do! check (not (String.IsNullOrWhiteSpace command)) "'command' must not be blank."
            do! check (not (command.Contains '\000')) "'command' must not contain NUL characters."

            return
                { command = command
                  timeoutMs = timeout }
        }

    let internal target arguments =
        parse arguments |> Result.map (fun request -> Target.Command request.command)

    let private captureNote capture =
        match capture with
        | ShellCaptureEnd.Complete -> ""
        | ShellCaptureEnd.PipeHeldOpen -> "\n[Output capture stopped: a background process kept the output pipe open.]"
        | ShellCaptureEnd.Failed reason -> $"\n[Output capture failed: %s{reason}]"

    /// The task outcome for a command that was not cancelled.
    let internal outcome (output: string) capture ending =
        let output = output + captureNote capture

        match ending with
        | ShellEnd.Exited code ->
            let body =
                if output = "" then "(no output)\n"
                elif output.EndsWith('\n') then output
                else output + "\n"

            Outcome.Returned [ Part.Text $"%s{body}Exit code: %d{code}" ]
        | ShellEnd.TimedOut(timeoutMs, conclusive) ->
            let remaining =
                if conclusive then
                    "its process tree was terminated."
                else
                    "the local sandbox client was stopped; the sandbox process may still be running."

            Outcome.Failed $"%s{output}\nCommand timed out after %d{timeoutMs} ms; %s{remaining}"
        | ShellEnd.OwnerFailed reason -> Outcome.Unknown $"%s{output}\nThe command's process owner failed: %s{reason}"

    // ---- process shell ----

    let private hostShell () =
        [ "/bin/bash"
          "/usr/bin/bash"
          "/usr/local/bin/bash"
          "/opt/homebrew/bin/bash" ]
        |> List.tryFind File.Exists
        |> Option.defaultValue "/bin/sh"

    let private fromPlan plan =
        let launched = ShellProcess.launch plan

        try
            // Commands read end of file; the core offers no interactive input.
            launched.stdin.Dispose()
        with _ ->
            launched.release ()
            reraise ()

        { stdout = launched.stdout
          stderr = launched.stderr
          stop = launched.stop
          completion = launched.completion
          release = launched.release
          conclusive = plan.terminationIsConclusive }

    let private windowsHost (directory: string) command =
        let child = CommandProcess.Start(command, directory)

        let completion =
            task {
                try
                    let! code = child.WaitForExitAsync CancellationToken.None
                    return Ok code
                // boundary: The completion task carries any process wait failure as its error value.
                with failure ->
                    return Error failure.Message
            }

        { stdout = child.StandardOutput
          stderr = child.StandardError
          stop = child.Stop
          completion = completion
          release = child.Dispose
          conclusive = true }

    let internal start backend (directory: string) command =
        match backend with
        | ShellBackend.Host when not (Path.IsPathFullyQualified directory && Directory.Exists directory) ->
            Error $"The working directory does not exist: %s{directory}"
        | ShellBackend.Host when OperatingSystem.IsWindows() -> Ok(windowsHost directory command)
        | ShellBackend.Host ->
            ExecutionEnvironment.plan directory command (ExecutionEnvironment.createHost (hostShell ()) [ "-c" ])
            |> Result.map fromPlan
        | ShellBackend.DockerSandbox binding ->
            ExecutionEnvironment.plan directory command (ExecutionEnvironment.createDocker binding)
            |> Result.map fromPlan

    /// Decodes one pipe as UTF-8 and passes each chunk on as it arrives. The loop state is local to this task.
    let private pump (stream: Stream) (sink: string -> unit) =
        task {
            let decoder = UTF8Encoding(false).GetDecoder()
            let bytes = Array.zeroCreate<byte> 8192
            let chars = Array.zeroCreate<char> (Encoding.UTF8.GetMaxCharCount bytes.Length)
            let mutable reading = true

            while reading do
                let! count = stream.ReadAsync(bytes.AsMemory())
                let flush = count = 0
                let decoded = decoder.GetChars(bytes, 0, count, chars, 0, flush)

                if decoded > 0 then
                    sink (String(chars, 0, decoded))

                reading <- not flush
        }

    /// Waits for both pipes to drain. The Linux process owner ends every descendant, so pipes reach end of
    /// file; elsewhere a background process can hold them open after the command exits.
    let private drain (pumps: Task) =
        task {
            let limit =
                if linux then
                    ResourceCleanup.timeout
                else
                    TimeSpan.FromSeconds 2.

            let! _ = Task.WhenAny(pumps, Task.Delay limit)

            return
                match pumps.Exception |> Option.ofObj with
                | _ when not pumps.IsCompleted -> ShellCaptureEnd.PipeHeldOpen
                | Some failure -> ShellCaptureEnd.Failed(failure.GetBaseException().Message)
                | None -> ShellCaptureEnd.Complete
        }

    /// Runs one command, streaming combined output to `context.write`.
    /// Cancellation and timeout stop the process tree; cancellation then propagates to the core.
    let internal execute backend (context: ToolContext) (request: Request) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            match start backend context.directory request.command with
            | Error reason -> return Outcome.Failed reason
            | Ok child ->
                let release =
                    lazy
                        (try
                            child.release ()
                            None
                         // boundary: Shell cleanup failures make the command outcome unknown.
                         with failure ->
                             Some failure.Message)

                try
                    let capture = ShellCapture(capturedCharacters, context.write)

                    let stdout = pump child.stdout capture.Add :> Task

                    let pumps =
                        if obj.ReferenceEquals(child.stderr, Stream.Null) then
                            stdout
                        else
                            Task.WhenAll(stdout, pump child.stderr capture.Add)

                    pumps.ContinueWith(
                        (fun (finished: Task) -> finished.Exception |> ignore),
                        TaskContinuationOptions.OnlyOnFaulted
                    )
                    |> ignore

                    use timeout = new CancellationTokenSource()
                    request.timeoutMs |> Option.iter timeout.CancelAfter

                    use stopping =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token)

                    let stopped =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use stopRegistration =
                        stopping.Token.Register(fun () ->
                            child.stop ()
                            stopped.TrySetResult() |> ignore)

                    let! _ = Task.WhenAny(child.completion :> Task, stopped.Task)
                    let stoppedFirst = not child.completion.IsCompleted

                    let! ending =
                        task {
                            try
                                let completion =
                                    if stoppedFirst then
                                        child.completion.WaitAsync ResourceCleanup.timeout
                                    else
                                        child.completion

                                match! completion with
                                | Error reason -> return ShellEnd.OwnerFailed reason
                                | Ok _ when stoppedFirst && timeout.IsCancellationRequested ->
                                    return ShellEnd.TimedOut(request.timeoutMs.Value, child.conclusive)
                                | Ok code -> return ShellEnd.Exited code
                            with :? TimeoutException as failure ->
                                return ShellEnd.OwnerFailed failure.Message
                        }

                    cancellation.ThrowIfCancellationRequested()
                    let! captured = drain pumps
                    stopRegistration.Dispose()

                    let ending =
                        match ending, release.Value with
                        | ShellEnd.OwnerFailed _, _
                        | _, None -> ending
                        | _, Some reason -> ShellEnd.OwnerFailed reason

                    cancellation.ThrowIfCancellationRequested()
                    return outcome capture.Text captured ending
                finally
                    release.Value |> ignore
        }

    let create (backend: ShellBackend) : ToolAdapter =
        let where =
            match backend with
            | ShellBackend.Host when OperatingSystem.IsWindows() -> "with the platform command shell on the host"
            | ShellBackend.Host -> "with bash on the host"
            | ShellBackend.DockerSandbox _ -> "in the Docker Sandbox"

        { spec =
            { name = "shell"
              description =
                $"Run a shell command %s{where}, in the working directory. stdout and stderr are combined. "
                + "Input is closed. A command still running after 10 seconds continues as a background task; "
                + "read its output file with `read` and stop it with `task_stop`. "
                + "Without `timeout_ms` the command runs until it ends or is stopped; "
                + "with it, the process tree is terminated at the timeout."
              schema =
                """{"type":"object","properties":{"command":{"type":"string","description":"The command to run."},"timeout_ms":{"type":"integer","minimum":1,"description":"Optional hard timeout in milliseconds."},"description":{"type":"string","description":"What the command does, in a few words."}},"required":["command"],"additionalProperties":false}""" }
          source =
            match backend with
            | ShellBackend.Host -> "Galatea"
            | ShellBackend.DockerSandbox _ -> "Docker Sandbox"
          kind =
            match backend with
            | ShellBackend.DockerSandbox _ -> ToolKind.Sandboxed
            | ShellBackend.Host -> ToolKind.Execute
          inlineWait = TimeSpan.FromSeconds 10.
          target = fun _ arguments -> target arguments
          run =
            fun context arguments cancellation ->
                match parse arguments with
                | Error reason -> Task.FromResult(Outcome.Failed reason)
                | Ok request -> execute backend context request cancellation }
