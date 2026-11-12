namespace Galatea.App

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type DockerSandboxConfig =
    { cli: string
      name: string
      workspace: string }

type DockerSandboxProcessResult =
    { exitCode: int
      stdout: string
      stderr: string }

type DockerSandboxRunner = string -> string list -> Result<DockerSandboxProcessResult, string>

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type DockerSandboxFailure =
    | InvalidCli
    | InvalidWorkspace
    | AgentDirectoryOverlap
    | CommandUnavailable of command: string
    | CommandFailed of command: string * exitCode: int
    | InvalidOutput of command: string
    | MissingBinding
    | BindingMismatch

    member this.Message =
        match this with
        | DockerSandboxFailure.InvalidCli -> "The sandbox CLI must be an existing absolute file path."
        | DockerSandboxFailure.InvalidWorkspace ->
            "The sandbox workspace and application data must be existing absolute directories without links in their paths."
        | DockerSandboxFailure.AgentDirectoryOverlap -> "The sandbox workspace must not overlap application data."
        | DockerSandboxFailure.CommandUnavailable command -> "The sandbox command is unavailable: " + command
        | DockerSandboxFailure.CommandFailed(command, exitCode) ->
            sprintf "The sandbox command failed with exit code %d: %s" exitCode command
        | DockerSandboxFailure.InvalidOutput command -> "The sandbox command returned unexpected output: " + command
        | DockerSandboxFailure.MissingBinding -> "The configured sandbox does not exist."
        | DockerSandboxFailure.BindingMismatch ->
            "The sandbox does not match the configured agent, workspace, or policy."

type DockerSandboxBinding =
    private
        { cliValue: string
          nameValue: string
          workspaceValue: string
          runnerValue: DockerSandboxRunner
          policyDigestValue: ContentDigest }

module DockerSandbox =

    [<Literal>]
    let private maximumOutputCharacters = 1024 * 1024

    let private pathComparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private samePath left right =
        String.Equals(left, right, pathComparison)

    let private within parent candidate =
        samePath parent candidate
        || candidate.StartsWith(
            (if Path.EndsInDirectorySeparator parent then
                 parent
             else
                 parent + Path.DirectorySeparatorChar.ToString()),
            pathComparison
        )

    let private normalizedDirectory (path: string) =
        let rec direct (path: string) =
            not (File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint)
            && match Path.GetDirectoryName path with
               | null
               | "" -> true
               | parent -> direct parent

        try
            if not (Path.IsPathFullyQualified path) then
                None
            else
                let full = Path.TrimEndingDirectorySeparator(Path.GetFullPath path)

                // Check the supplied path before normalization can erase a link followed by "..".
                if Directory.Exists full && direct path then
                    Some full
                else
                    None
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? IOException
        | :? UnauthorizedAccessException -> None

    let private currentWslDistribution () =
        if OperatingSystem.IsLinux() then
            Environment.GetEnvironmentVariable "WSL_DISTRO_NAME"
            |> Option.ofObj
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
        else
            None

    let private mountedDirectory wslDistribution path =
        normalizedDirectory path
        |> Option.orElseWith (fun () ->
            wslDistribution
            |> Option.bind (fun distribution ->
                let prefix = "\\\\wsl.localhost\\" + distribution

                if distribution.IndexOfAny([| '\\'; '/' |]) >= 0 then
                    None
                elif String.Equals(path, prefix, StringComparison.OrdinalIgnoreCase) then
                    normalizedDirectory "/"
                elif path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase) then
                    path.Substring(prefix.Length).Replace('\\', '/') |> normalizedDirectory
                else
                    None))

    let private readBounded (reader: TextReader) cancellation =
        task {
            let buffer = Array.zeroCreate<char> 4096
            let output = StringBuilder()
            let mutable reading = true
            let mutable exceeded = false

            while reading && not exceeded do
                let! count = reader.ReadAsync(buffer.AsMemory(), cancellation)

                if count = 0 then
                    reading <- false
                elif output.Length > maximumOutputCharacters - count then
                    exceeded <- true
                else
                    output.Append(buffer, 0, count) |> ignore

            return if exceeded then Error() else Ok(output.ToString())
        }

    let internal runProcess (cancellation: CancellationToken) : DockerSandboxRunner =
        fun cli arguments ->
            try
                let start = ProcessStartInfo()
                start.FileName <- cli
                arguments |> List.iter start.ArgumentList.Add
                start.UseShellExecute <- false
                start.CreateNoWindow <- true
                start.RedirectStandardOutput <- true
                start.RedirectStandardError <- true
                start.StandardOutputEncoding <- UTF8Encoding(false, true)
                start.StandardErrorEncoding <- UTF8Encoding(false, true)

                use childProcess = new Process(StartInfo = start)

                if not (childProcess.Start()) then
                    Error "process did not start"
                else
                    try
                        let stdout = readBounded childProcess.StandardOutput cancellation
                        let stderr = readBounded childProcess.StandardError cancellation
                        let exited = childProcess.WaitForExitAsync(cancellation)

                        Task
                            .WhenAll(stdout :> Task, stderr :> Task, exited)
                            .WaitAsync(cancellation)
                            .GetAwaiter()
                            .GetResult()

                        match stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult() with
                        | Ok output, Ok error ->
                            Ok
                                { exitCode = childProcess.ExitCode
                                  stdout = output
                                  stderr = error }
                        | _ -> Error "process output exceeded the activation limit"
                    finally
                        if not childProcess.HasExited then
                            childProcess.Kill(true)
            with
            | :? OperationCanceledException -> Error "process timed out"
            | :? Win32Exception as failure -> Error failure.Message
            // Process.Start and Process.HasExited throw InvalidOperationException for an unusable start or a missing process.
            | :? InvalidOperationException as failure -> Error failure.Message
            | :? IOException as failure -> Error failure.Message
            | :? DecoderFallbackException as failure -> Error failure.Message

    let private productionRunner cli arguments =
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
        runProcess deadline.Token cli arguments

    let private run runner cli command arguments =
        runner cli arguments
        |> Result.mapError (fun _ -> DockerSandboxFailure.CommandUnavailable command)
        |> Result.bind (fun result ->
            if result.exitCode = 0 then
                Ok result.stdout
            else
                Error(DockerSandboxFailure.CommandFailed(command, result.exitCode)))

    let private stringProperty (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, property -> JsonValue.tryString property
        | _ -> None

    let private hasUniqueProperties (value: JsonElement) =
        let names = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        value.EnumerateObject() |> Seq.forall (fun property -> names.Add property.Name)

    let private sandboxRow (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            Error(DockerSandboxFailure.InvalidOutput "sbx ls --json")
        elif not (hasUniqueProperties value) then
            Error(DockerSandboxFailure.InvalidOutput "sbx ls --json")
        else
            match
                stringProperty "name" value,
                stringProperty "agent" value,
                stringProperty "status" value,
                stringProperty "workspace" value
            with
            | Some name, Some agent, Some status, Some workspace -> Ok(name, agent, status, workspace)
            | _ -> Error(DockerSandboxFailure.InvalidOutput "sbx ls --json")

    let private sandboxRows (output: string) =
        try
            use document = JsonDocument.Parse output

            let rows =
                match document.RootElement.ValueKind with
                | JsonValueKind.Array -> Some document.RootElement
                | JsonValueKind.Object when hasUniqueProperties document.RootElement ->
                    match document.RootElement.TryGetProperty "sandboxes" with
                    | true, value when value.ValueKind = JsonValueKind.Array -> Some value
                    | _ -> None
                | _ -> None

            match rows with
            | None -> Error(DockerSandboxFailure.InvalidOutput "sbx ls --json")
            | Some values ->
                values.EnumerateArray()
                |> Seq.fold
                    (fun result value ->
                        result
                        |> Result.bind (fun parsed -> sandboxRow value |> Result.map (fun row -> row :: parsed)))
                    (Ok [])
                |> Result.map List.rev
        with :? JsonException ->
            Error(DockerSandboxFailure.InvalidOutput "sbx ls --json")

    let private jsonDigest command (output: string) =
        try
            use document = JsonDocument.Parse output

            let rec write (writer: Utf8JsonWriter) (value: JsonElement) =
                match value.ValueKind with
                | JsonValueKind.Object ->
                    let properties =
                        value.EnumerateObject()
                        |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left.Name, right.Name))
                        |> Seq.toList

                    if
                        properties |> List.map _.Name |> List.distinct |> List.length
                        <> properties.Length
                    then
                        raise (JsonException "duplicate object field")

                    writer.WriteStartObject()

                    for property in properties do
                        writer.WritePropertyName property.Name
                        write writer property.Value

                    writer.WriteEndObject()
                | JsonValueKind.Array ->
                    writer.WriteStartArray()

                    for item in value.EnumerateArray() do
                        write writer item

                    writer.WriteEndArray()
                | _ -> value.WriteTo writer

            use bytes = new MemoryStream()

            use writer = new Utf8JsonWriter(bytes)
            write writer document.RootElement
            writer.Flush()
            let canonical = bytes.ToArray()

            Ok(ContentDigest.compute canonical)
        with
        | :? JsonException
        | :? Text.EncoderFallbackException -> Error(DockerSandboxFailure.InvalidOutput command)

    let activateWith runner agentDirectory (config: DockerSandboxConfig) =
        let wslDistribution = currentWslDistribution ()

        let cli =
            try
                Some(Path.GetFullPath config.cli)
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> None

        match cli, normalizedDirectory agentDirectory, normalizedDirectory config.workspace with
        | Some cli, Some agent, Some workspace when File.Exists cli ->
            if within workspace agent || within agent workspace then
                Error DockerSandboxFailure.AgentDirectoryOverlap
            else
                run runner cli "sbx version" [ "version" ]
                |> Result.bind (fun _ ->
                    run runner cli "sbx ls --json" [ "ls"; "--json" ]
                    |> Result.bind sandboxRows
                    |> Result.bind (fun rows ->
                        match rows |> List.filter (fun (name, _, _, _) -> name = config.name) with
                        | [] -> Error DockerSandboxFailure.MissingBinding
                        | [ _, "shell", status, mounted ] when
                            not (String.IsNullOrWhiteSpace status)
                            && (mountedDirectory wslDistribution mounted |> Option.exists (samePath workspace))
                            ->
                            run runner cli "sbx policy ls --json" [ "policy"; "ls"; config.name; "--json" ]
                            |> Result.bind (jsonDigest "sbx policy ls --json")
                            |> Result.map (fun policyDigest ->
                                { cliValue = cli
                                  nameValue = config.name
                                  workspaceValue = workspace
                                  runnerValue = runner
                                  policyDigestValue = policyDigest })
                        | [ _ ] -> Error DockerSandboxFailure.BindingMismatch
                        | _ -> Error(DockerSandboxFailure.InvalidOutput "sbx ls --json")))
        | None, _, _
        | Some _, _, _ when not (File.Exists config.cli) -> Error DockerSandboxFailure.InvalidCli
        | _ -> Error DockerSandboxFailure.InvalidWorkspace

    let activate agentDirectory config =
        activateWith productionRunner agentDirectory config

    let cli binding = binding.cliValue
    let name binding = binding.nameValue
    let workspace binding = binding.workspaceValue

    let validatePolicy binding =
        run binding.runnerValue binding.cliValue "sbx policy ls --json" [ "policy"; "ls"; binding.nameValue; "--json" ]
        |> Result.bind (jsonDigest "sbx policy ls --json")
        |> Result.bind (fun digest ->
            if digest = binding.policyDigestValue then
                Ok()
            else
                Error DockerSandboxFailure.BindingMismatch)

    let execArguments binding workingDirectory command =
        [ "exec"
          "-i"
          "--workdir"
          workingDirectory
          binding.nameValue
          "/bin/sh"
          "-c"
          command ]
