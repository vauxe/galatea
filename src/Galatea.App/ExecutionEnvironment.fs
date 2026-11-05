namespace Galatea.App

open System
open System.IO
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

type internal CommandPlan =
    { program: string
      arguments: string list
      hostWorkingDirectory: string
      terminationIsConclusive: bool }

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type CommandFailure =
    | Refused of reason: string
    | Indeterminate of reason: string

    member this.Message =
        match this with
        | CommandFailure.Refused reason -> "Refused: " + reason
        | CommandFailure.Indeterminate reason -> "Outcome unknown: " + reason

type ExecutionEnvironment =
    private
    | Host of program: string * arguments: string list
    | DockerSandbox of DockerSandboxBinding

module ExecutionEnvironment =
    let internal createHost program arguments =
        ExecutionEnvironment.Host(program, arguments)

    let internal createHostForTests program arguments = createHost program arguments

    let createDocker binding =
        ExecutionEnvironment.DockerSandbox binding

    let workingDirectory directory requested =
        // Resolve arguments without inspecting the host filesystem. Paths belong to the selected execution environment.
        try
            let requested = Option.defaultValue "." requested

            if String.IsNullOrWhiteSpace requested || requested.Contains '\000' then
                Error "Invalid command working directory."
            else
                Ok(Path.GetFullPath(requested, directory))
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> Error "Invalid command working directory."

    let internal plan workingDirectory command environment =
        match environment with
        | ExecutionEnvironment.Host(program, arguments) ->
            Ok
                { program = program
                  arguments = arguments @ [ command ]
                  hostWorkingDirectory = workingDirectory
                  terminationIsConclusive = true }
        | ExecutionEnvironment.DockerSandbox binding ->
            DockerSandbox.validatePolicy binding
            |> Result.mapError _.Message
            |> Result.map (fun () ->
                { program = DockerSandbox.cli binding
                  arguments = DockerSandbox.execArguments binding workingDirectory command
                  hostWorkingDirectory = DockerSandbox.workspace binding
                  terminationIsConclusive = false })

    let description environment =
        match environment with
        | ExecutionEnvironment.Host _ -> "configured host process"
        | ExecutionEnvironment.DockerSandbox _ -> "Docker Sandbox"

    let private readBounded maximum overflow (cancellation: CancellationToken) (stream: Stream) =
        task {
            use output = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable reading = true

            while reading do
                let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)

                if count = 0 then
                    reading <- false
                elif output.Length + int64 count > int64 maximum then
                    raise (overflow ())
                else
                    output.Write(buffer, 0, count)

            return output.ToArray()
        }

    /// Run a bounded command with EOF input and separate output channels.
    /// A failed command after launch may have effects even when local cleanup succeeds.
    let internal runPlan (launch: CommandPlan) maximumOutput (cancellation: CancellationToken) =
        task {
            let mutable started = false

            try
                cancellation.ThrowIfCancellationRequested()
                use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                deadline.CancelAfter(TimeSpan.FromSeconds 30.)

                let start =
                    ProcessStartInfo(
                        launch.program,
                        WorkingDirectory = launch.hostWorkingDirectory,
                        UseShellExecute = false
                    )

                for argument in launch.arguments do
                    start.ArgumentList.Add argument

                let owner = OwnedProcess.start start
                started <- true
                use _stop = deadline.Token.Register owner.stop

                try
                    let overflow () =
                        deadline.Cancel()
                        InvalidDataException "Command output exceeds the tool limit." :> exn

                    let read maximum stream =
                        readBounded maximum overflow deadline.Token stream

                    let output = read maximumOutput owner.child.StandardOutput.BaseStream
                    let error = read 65_536 owner.child.StandardError.BaseStream

                    owner.child.StandardInput.Close()

                    let completion = owner.completion.WaitAsync deadline.Token
                    do! Task.WhenAll [| output :> Task; error :> Task; completion :> Task |]
                    let! exitCode = completion
                    let! bytes = output
                    let! diagnostics = error

                    if exitCode <> 0 then
                        invalidOp (
                            sprintf
                                "Command exited with code %d: %s"
                                exitCode
                                (Text.Encoding.UTF8.GetString diagnostics)
                        )

                    return Ok bytes
                finally
                    owner.close ()
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException(cancellation))
            | failure ->
                return
                    Error(
                        if started then
                            CommandFailure.Indeterminate failure.Message
                        else
                            CommandFailure.Refused failure.Message
                    )
        }


    let internal run environment directory command maximumOutput cancellation =
        match plan directory command environment with
        | Ok launch -> runPlan launch maximumOutput cancellation
        | Error error -> Task.FromResult(Error(CommandFailure.Refused error))

    /// Read a regular file through the selected environment, never through a host path fallback.
    let readFile environment directory requested maximumBytes (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            if String.IsNullOrWhiteSpace requested || requested.Contains '\000' then
                return Error(CommandFailure.Refused "Image path must be nonblank and contain no NUL characters.")
            else
                match environment with
                | ExecutionEnvironment.Host _ ->
                    try
                        let path = Path.GetFullPath(requested, directory)

                        use stream =
                            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true)

                        if stream.Length > int64 maximumBytes then
                            return Error(CommandFailure.Indeterminate "Image exceeds the content size limit.")
                        else
                            let! bytes =
                                readBounded
                                    maximumBytes
                                    (fun () -> InvalidOperationException "Image exceeds the content size limit." :> exn)
                                    cancellation
                                    stream

                            return Ok bytes
                    with
                    | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        return raise (OperationCanceledException(cancellation))
                    | failure -> return Error(CommandFailure.Indeterminate failure.Message)
                | ExecutionEnvironment.DockerSandbox _ ->
                    let path =
                        (if requested.StartsWith("/", StringComparison.Ordinal) then
                             requested
                         else
                             "./" + requested)
                        |> fun value -> "'" + value.Replace("'", "'\"'\"'") + "'"

                    let command =
                        sprintf
                            "if [ -f %s ]; then exec head -c %d -- %s; else printf 'Image path is not a regular file.\\n' >&2; exit 1; fi"
                            path
                            (maximumBytes + 1)
                            path

                    let! result = run environment directory command (maximumBytes + 1) cancellation

                    return
                        result
                        |> Result.bind (fun bytes ->
                            if bytes.Length > maximumBytes then
                                Error(CommandFailure.Indeterminate "Image exceeds the content size limit.")
                            else
                                Ok bytes)
        }
