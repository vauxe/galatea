module Runner

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading.Tasks

[<CLIMutable>]
type TaskDefinition =
    { id: string
      objective: string
      timeoutSeconds: int
      budgetTokens: int64
      requires: string array
      grader: string array }

[<CLIMutable>]
type Executor =
    { name: string
      model: string
      reasoning: string
      measurement: string
      capabilities: string array
      platforms: string array
      command: string array
      environment: Dictionary<string, string> }

type ProcessResult =
    { exitCode: Nullable<int>
      timedOut: bool
      elapsedMs: int64
      outputTruncated: bool
      error: string }

type TrialResult =
    { task: string
      trial: int
      status: string
      reason: string
      definitionDigest: string
      executor: ProcessResult
      grader: ProcessResult
      requestedBudgetTokens: int64
      inputTokens: Nullable<int64>
      outputTokens: Nullable<int64>
      cost: Nullable<decimal> }

let jsonOptions =
    JsonSerializerOptions(WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)

let writeJson path value =
    File.WriteAllText(path, JsonSerializer.Serialize(value, jsonOptions))

let private readJson<'a> path =
    let value = JsonSerializer.Deserialize<'a>(File.ReadAllText path, jsonOptions)

    if obj.ReferenceEquals(value, null) then
        invalidArg "path" "Empty JSON definition."

    value

let digest (bytes: byte array) =
    SHA256.HashData bytes |> Convert.ToHexStringLower

let rec files root =
    Directory.EnumerateFileSystemEntries root
    |> Seq.sort
    |> Seq.collect (fun path ->
        let attributes = File.GetAttributes path

        if attributes.HasFlag FileAttributes.ReparsePoint then
            invalidArg "root" ("Fixture contains a link: " + path)
        elif attributes.HasFlag FileAttributes.Directory then
            if Set.contains (Path.GetFileName path) (set [ "bin"; "obj"; ".git" ]) then
                Seq.empty
            else
                files path
        else
            Seq.singleton path)

let directoryDigest root =
    use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256

    for path in files root do
        let name = Path.GetRelativePath(root, path).Replace('\\', '/')
        let bytes = File.ReadAllBytes path
        hash.AppendData(Encoding.UTF8.GetBytes(name + "\000" + string bytes.LongLength + "\000"))
        hash.AppendData bytes

    hash.GetHashAndReset() |> Convert.ToHexStringLower

let copyTree source destination =
    Directory.CreateDirectory destination |> ignore

    for path in files source do
        let target = Path.Combine(destination, Path.GetRelativePath(source, path))
        Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
        File.Copy(path, target, false)

let private nonempty name (value: string) =
    if String.IsNullOrWhiteSpace value then
        invalidArg name "A value is required."

let private arrayRequired name value =
    if obj.ReferenceEquals(value, null) then
        invalidArg name "An array is required."

let loadTask path =
    let value = readJson<TaskDefinition> path
    nonempty "id" value.id

    if value.id |> Seq.exists (fun c -> not (Char.IsAsciiLetterOrDigit c || c = '-')) then
        invalidArg "id" "Task ids contain only ASCII letters, digits, and hyphens."

    nonempty "objective" value.objective

    if value.timeoutSeconds < 1 || value.timeoutSeconds > 3600 then
        invalidArg "timeoutSeconds" "Expected 1 to 3600 seconds."

    if value.budgetTokens < 1L then
        invalidArg "budgetTokens" "Expected a positive budget."

    arrayRequired "requires" value.requires
    arrayRequired "grader" value.grader

    if value.grader.Length = 0 then
        invalidArg "grader" "A grading command is required."

    value

let loadExecutor path =
    let value = readJson<Executor> path
    nonempty "name" value.name
    nonempty "model" value.model

    if value.measurement <> "harness" && value.measurement <> "capability" then
        invalidArg "measurement" "Expected harness or capability."

    arrayRequired "command" value.command
    arrayRequired "capabilities" value.capabilities
    arrayRequired "platforms" value.platforms

    if value.command.Length = 0 then
        invalidArg "command" "An executable is required."

    if obj.ReferenceEquals(value.environment, null) then
        invalidArg "environment" "An environment object is required."

    value

let private emptyProcess =
    { exitCode = Nullable()
      timedOut = false
      elapsedMs = 0L
      outputTruncated = false
      error = "" }

// Drain both pipes even after the capture limit, so verbose children cannot deadlock.
let runProcess workdir (command: string array) environment input timeoutSeconds logPrefix =
    let watch = Stopwatch.StartNew()

    try
        let start =
            ProcessStartInfo(command[0], WorkingDirectory = workdir, UseShellExecute = false)

        start.RedirectStandardInput <- true
        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true

        for argument in command |> Array.skip 1 do
            start.ArgumentList.Add argument

        for name, value in environment do
            start.Environment[name] <- value

        use child = new Process(StartInfo = start)

        if not (child.Start()) then
            failwith "The process did not start."

        let capture (stream: Stream) path =
            task {
                use output = File.Create path
                let buffer = Array.zeroCreate<byte> 8192
                let mutable retained = 0
                let mutable truncated = false
                let mutable reading = true

                while reading do
                    let! count = stream.ReadAsync(buffer.AsMemory())

                    if count = 0 then
                        reading <- false
                    else
                        let keep = min count (1_048_576 - retained)

                        if keep > 0 then
                            do! output.WriteAsync(buffer.AsMemory(0, keep))

                        retained <- retained + keep
                        truncated <- truncated || keep < count

                return truncated
            }

        let stdout = capture child.StandardOutput.BaseStream (logPrefix + ".stdout")
        let stderr = capture child.StandardError.BaseStream (logPrefix + ".stderr")

        let writing =
            task {
                try
                    do! child.StandardInput.WriteAsync(input: string)
                    child.StandardInput.Close()
                with :? IOException ->
                    ()
            }

        let timedOut = not (child.WaitForExit(timeoutSeconds * 1000))

        if timedOut then
            try
                child.Kill(true)
            with :? InvalidOperationException ->
                ()

        let exited = child.WaitForExit(5000)

        let drained =
            Task.WhenAll([| stdout :> Task; stderr :> Task; writing :> Task |]).Wait(5000)

        { exitCode = if exited then Nullable child.ExitCode else Nullable()
          timedOut = timedOut
          elapsedMs = watch.ElapsedMilliseconds
          outputTruncated = if drained then stdout.Result || stderr.Result else true
          error =
            if exited && drained then
                ""
            else
                "Process or output pipes did not close." }
    with failure ->
        { emptyProcess with
            elapsedMs = watch.ElapsedMilliseconds
            error = failure.Message }

let private expand replacements (value: string) =
    (value, replacements)
    ||> List.fold (fun text (name, replacement: string) ->
        text.Replace("{" + name + "}", replacement, StringComparison.Ordinal))

let platform =
    if OperatingSystem.IsWindows() then "windows"
    elif OperatingSystem.IsMacOS() then "macos"
    else "linux"

let runTrial repo output executor taskDirectory trial =
    let taskPath = Path.Combine(taskDirectory, "task.json")
    let definition = loadTask taskPath
    let runDirectory = Path.Combine(output, definition.id, string trial)

    if Directory.Exists runDirectory then
        invalidArg "output" "Trial already exists; use a new output directory."

    Directory.CreateDirectory runDirectory |> ignore
    let snapshot = Path.Combine(runDirectory, "definition")
    copyTree taskDirectory snapshot
    let definitionDigest = directoryDigest snapshot
    let workspace = Path.Combine(runDirectory, "workspace")
    let fixture = Path.Combine(snapshot, "workspace")

    if Directory.Exists fixture then
        copyTree fixture workspace
    else
        Directory.CreateDirectory workspace |> ignore

    let replacements =
        [ "repo", repo
          "run", runDirectory
          "task", snapshot
          "workspace", workspace
          "budget", string definition.budgetTokens ]

    let missing =
        Set.difference (Set.ofArray definition.requires) (Set.ofArray executor.capabilities)

    let supported =
        executor.platforms.Length = 0 || Array.contains platform executor.platforms

    let executed, graded, status, reason =
        if not supported then
            emptyProcess, emptyProcess, "unsupported", "Executor does not support this operating system."
        elif not (Set.isEmpty missing) then
            emptyProcess, emptyProcess, "unsupported", "Missing capabilities: " + String.concat ", " missing
        else
            let executed =
                runProcess
                    workspace
                    (Array.map (expand replacements) executor.command)
                    (executor.environment
                     |> Seq.map (fun entry -> entry.Key, expand replacements entry.Value)
                     |> Seq.toList)
                    (definition.objective + Environment.NewLine)
                    definition.timeoutSeconds
                    (Path.Combine(runDirectory, "executor"))

            let graded =
                runProcess
                    workspace
                    (Array.map (expand replacements) definition.grader)
                    []
                    ""
                    60
                    (Path.Combine(runDirectory, "grader"))

            if executed.error <> "" || graded.error <> "" || graded.timedOut then
                executed, graded, "error", "Executor or grader infrastructure failed; inspect the logs."
            elif executed.timedOut then
                executed, graded, "timeout", "Task deadline exhausted."
            elif executed.exitCode <> Nullable 0 then
                executed, graded, "failed", "Executor exited unsuccessfully."
            elif graded.exitCode = Nullable 0 then
                executed, graded, "passed", "Artifact checks passed."
            elif graded.exitCode = Nullable 1 then
                executed, graded, "failed", "Artifact checks failed."
            else
                executed, graded, "error", "Grader must exit 0 for pass or 1 for a failed check."

    let result =
        { task = definition.id
          trial = trial
          status = status
          reason = reason
          definitionDigest = definitionDigest
          executor = executed
          grader = graded
          requestedBudgetTokens = definition.budgetTokens
          inputTokens = Nullable()
          outputTokens = Nullable()
          cost = Nullable() }

    writeJson (Path.Combine(runDirectory, "result.json")) result
    result

let runSuite repo suite executorPath output trials live =
    if trials < 1 || trials > 100 then
        invalidArg "trials" "Expected 1 to 100 trials."

    let executor = loadExecutor executorPath

    if executor.measurement = "capability" && not live then
        invalidArg "executor" "Capability runs require separately authorized --live."

    if Directory.Exists output then
        invalidArg "output" "Use a new output directory."

    let tasks =
        Directory.GetDirectories suite
        |> Array.sort
        |> Array.filter (fun path -> File.Exists(Path.Combine(path, "task.json")))

    if tasks.Length = 0 then
        invalidArg "suite" "No tasks found."

    let ids =
        tasks |> Array.map (fun path -> (loadTask (Path.Combine(path, "task.json"))).id)

    if (Set.ofArray ids).Count <> ids.Length then
        invalidArg "suite" "Duplicate task ids."

    Directory.CreateDirectory output |> ignore

    let git =
        runProcess repo [| "git"; "rev-parse"; "HEAD" |] [] "" 10 (Path.Combine(output, "revision"))

    let revision =
        if git.exitCode = Nullable 0 then
            File.ReadAllText(Path.Combine(output, "revision.stdout")).Trim()
        else
            "unknown"

    let sourceDigest = directoryDigest (Path.Combine(repo, "src"))

    writeJson
        (Path.Combine(output, "run.json"))
        {| revision = revision
           sourceDigest = sourceDigest
           executorDigest = File.ReadAllBytes executorPath |> digest
           runnerDigest = File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, __SOURCE_FILE__)) |> digest
           model = executor.model
           reasoning = executor.reasoning
           measurement = executor.measurement
           platform = platform
           trials = trials
           startedAt = DateTimeOffset.UtcNow
           budgetEnforcedByRunner = false |}

    let results =
        [| for path in tasks do
               for trial in 1..trials do
                   let result = runTrial repo output executor path trial
                   printfn "%s trial %d: %s" result.task trial result.status
                   yield result |]

    writeJson (Path.Combine(output, "results.json")) results
    results
