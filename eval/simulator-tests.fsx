open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let app = Path.Combine(repo, "eval/Galatea.Eval/bin/Debug/net10.0/Galatea.Eval.dll")

if not (File.Exists app) then
    failwith "Build the solution before running simulator tests."

let assertThat condition message =
    if not condition then
        failwith message

type Started =
    { child: Process
      stdout: Task<string>
      stderr: Task<string> }

let started = ResizeArray<Started>()

let launchWith tempOverride arguments =
    let info = ProcessStartInfo("dotnet")
    info.ArgumentList.Add app
    info.ArgumentList.Add "simulator"
    arguments |> List.iter info.ArgumentList.Add
    info.WorkingDirectory <- repo
    info.UseShellExecute <- false
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true

    match tempOverride with
    | Some path -> info.Environment["TMPDIR"] <- path
    | None -> ()

    let child = Process.Start info |> nonNull

    let run =
        { child = child
          stdout = child.StandardOutput.ReadToEndAsync()
          stderr = child.StandardError.ReadToEndAsync() }

    started.Add run
    run

let launch arguments = launchWith None arguments

let finish (run: Started) =
    if not (run.child.WaitForExit 120000) then
        run.child.Kill(true)
        failwith "Simulator did not exit within two minutes."

    run.child.ExitCode, run.stdout.GetAwaiter().GetResult(), run.stderr.GetAwaiter().GetResult()

let artifactPath (output: string) =
    let prefix = "Simulator artifacts: "

    let paths =
        output.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter (fun line -> line.StartsWith(prefix, StringComparison.Ordinal))

    assertThat (paths.Length = 1) ("Expected one simulator artifact path in stdout: " + output)
    let path = paths[0].Substring(prefix.Length)
    assertThat (Path.IsPathFullyQualified path) ("Artifact path is not absolute: " + path)
    assertThat (Path.GetFullPath path = path) ("Artifact path is not normalized: " + path)
    path

let checkRun outputRoot (exitCode: int, stdout: string, stderr: string) =
    assertThat (exitCode = 0) (sprintf "Simulator failed (%d):\n%s\n%s" exitCode stdout stderr)

    assertThat
        (stdout.Contains("Simulator verified:", StringComparison.Ordinal))
        "Simulator did not report verification."

    let path = artifactPath stdout

    assertThat
        (stdout.Contains("Simulator finished. Artifacts: " + path, StringComparison.Ordinal))
        "The completion message did not report its artifact path."

    assertThat (Directory.Exists path) ("Missing simulator run directory: " + path)
    assertThat (Path.GetDirectoryName path = outputRoot) ("Run directory is outside its output root: " + path)

    assertThat
        ((Path.GetFileName path).StartsWith("run-", StringComparison.Ordinal))
        "Run directory has an unexpected name."

    for name in
        [ "request-001.json"
          "request-002.json"
          "request-006.json"
          "response-001.sse"
          "response-002.sse"
          "response-006.sse"
          "client-events.jsonl"
          "backend.log" ] do
        let file = Path.Combine(path, name)
        assertThat (File.Exists file) ("Missing simulator artifact: " + file)

        if name <> "backend.log" then
            assertThat ((FileInfo file).Length > 0L) ("Empty simulator artifact: " + file)

    for name in
        [ "workspace/sample.txt"
          "data/galatea/config.json"
          "data/galatea/store/agent.sqlite" ] do
        let file = Path.Combine(outputRoot, name)
        assertThat (File.Exists file) ("Missing persistent simulator file: " + file)

    path

let acceptedSessions artifact =
    let events = Path.Combine(artifact, "client-events.jsonl")

    let sessions =
        File.ReadAllLines events
        |> Array.choose (fun line ->
            use parsed = JsonDocument.Parse line
            let item = parsed.RootElement

            if item.GetProperty("kind").GetString() = "accepted" then
                Some(item.GetProperty("session").GetString() |> nonNull)
            else
                None)

    assertThat (sessions.Length = 3) ("Expected three admissions in " + events)
    assertThat (sessions[0] = sessions[1]) "Repeat input changed Session identity."
    assertThat (sessions[0] <> sessions[2]) "Fresh conversation reused the first Session."
    sessions

let rec containsText (needle: string) (value: JsonElement) =
    match value.ValueKind with
    | JsonValueKind.String -> (value.GetString() |> nonNull).Contains(needle, StringComparison.Ordinal)
    | JsonValueKind.Array -> value.EnumerateArray() |> Seq.exists (containsText needle)
    | JsonValueKind.Object ->
        value.EnumerateObject()
        |> Seq.exists (fun property -> containsText needle property.Value)
    | _ -> false

let requestContains needle artifact =
    use parsed =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(artifact, "request-001.json")))

    containsText needle parsed.RootElement

let waitForRootLock outputRoot (run: Started) =
    let path = Path.Combine(outputRoot, ".simulator-state")
    let timer = Stopwatch.StartNew()

    let locked () =
        if not (File.Exists path) then
            false
        else
            try
                use probe =
                    new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

                false
            with :? IOException ->
                true

    while not (locked ())
          && not run.child.HasExited
          && timer.Elapsed < TimeSpan.FromSeconds 20.0 do
        Thread.Sleep 25

    assertThat (locked ()) ("Simulator did not acquire its persistent-root lock: " + path)
    assertThat (not run.child.HasExited) "Simulator exited before concurrent runs could be checked."

let root =
    Path.Combine(Path.GetTempPath(), "galatea-simulator-tests-" + Guid.NewGuid().ToString("N"))

let outputRoot =
    Path.Combine(root, "long-output-root-for-simulator-regression-tests")

let otherRoot = Path.Combine(root, "independent-output-root")
let defaultTemp = Directory.CreateTempSubdirectory("gs-")

let defaultRoot =
    Path.Combine(defaultTemp.FullName, "galatea-simulator-" + Environment.UserName)

let sentinel = Path.Combine(outputRoot, "keep-this-file.txt")
let sentinelText = "Existing output root content must survive every run.\n"
let sample = Path.Combine(outputRoot, "workspace", "sample.txt")

let workspaceSentinel =
    Path.Combine(outputRoot, "workspace", "keep-this-workspace-file.txt")

let preference = Path.Combine(outputRoot, "data", "galatea", "tui.json")
let preferenceText = "{}\n"
let previousPrompt = "请再查看 sample.txt，重新报告蓝色星星的数量。"

try
    Directory.CreateDirectory outputRoot |> ignore
    Directory.CreateDirectory otherRoot |> ignore
    File.WriteAllText(sentinel, sentinelText)

    let runExplicit () =
        launch [ "--output"; outputRoot; "--verify" ] |> finish |> checkRun outputRoot

    let first = runExplicit ()
    let firstSessions = acceptedSessions first
    assertThat (not (requestContains previousPrompt first)) "A fresh store contained earlier simulator history."

    let sampleWithNote = File.ReadAllText(sample) + "Retained workspace note.\n"
    File.WriteAllText(sample, sampleWithNote)
    File.WriteAllText(workspaceSentinel, sentinelText)
    File.WriteAllText(preference, preferenceText)

    let second = runExplicit ()
    let secondSessions = acceptedSessions second
    assertThat (first <> second) "Sequential simulator runs reused an artifact directory."
    assertThat (firstSessions = secondSessions) "Restart changed the two persistent Session identities."

    assertThat
        (requestContains previousPrompt second)
        "The second launch did not include prior Session history in its first model request."

    assertThat (File.ReadAllText workspaceSentinel = sentinelText) "An existing workspace file changed."
    assertThat (File.ReadAllText sample = sampleWithNote) "The simulator reset the existing sample file."
    assertThat (File.ReadAllText preference = preferenceText) "An existing preference file changed."
    printfn "PASS sequential launches retain Sessions, history, workspace, and preferences"

    let firstConcurrent = launch [ "--output"; outputRoot; "--verify" ]
    waitForRootLock outputRoot firstConcurrent
    let independent = launch [ "--output"; otherRoot; "--verify" ]
    waitForRootLock otherRoot independent

    let rejectedCode, rejectedStdout, rejectedStderr =
        launch [ "--output"; outputRoot; "--verify" ] |> finish

    assertThat (rejectedCode <> 0) "Concurrent use of the same persistent root unexpectedly succeeded."

    assertThat
        (rejectedStderr.Contains("already in use", StringComparison.OrdinalIgnoreCase))
        ("The concurrent rejection did not explain the root lock:\n"
         + rejectedStdout
         + rejectedStderr)

    assertThat (not firstConcurrent.child.HasExited) "The first same-root run ended before lock rejection."
    assertThat (not independent.child.HasExited) "The independent run ended before lock rejection."

    let concurrentPath = finish firstConcurrent |> checkRun outputRoot
    let independentPath = finish independent |> checkRun otherRoot
    let all = [| first; second; concurrentPath |]
    assertThat ((all |> Array.distinct).Length = 3) "Simulator runs reused an artifact directory."
    assertThat (independentPath <> concurrentPath) "Separate roots reused an artifact directory."

    let actualRuns =
        Directory.GetDirectories(outputRoot, "run-*")
        |> Array.map Path.GetFullPath
        |> Set.ofArray

    assertThat (actualRuns = Set.ofArray all) "The rejected same-root run created an artifact directory."
    assertThat (File.ReadAllText sentinel = sentinelText) "An existing output file changed."
    printfn "PASS same-root concurrency is rejected and separate roots run concurrently"

    let defaultResult = launchWith (Some defaultTemp.FullName) [ "--verify" ] |> finish
    let defaultPath = checkRun defaultRoot defaultResult
    assertThat (Path.GetDirectoryName defaultPath = defaultRoot) "The default root ignored TMPDIR."
    assertThat (not (all |> Array.contains defaultPath)) "Default run reused an explicit artifact directory."
    printfn "PASS default root stays under an isolated short temporary directory"

    let missingTemp = Path.Combine(root, "missing-temp-directory")

    let failureCode, failureStdout, failureStderr =
        launchWith (Some missingTemp) [ "--output"; outputRoot; "--verify" ] |> finish

    assertThat (failureCode <> 0) "The runtime-directory fault unexpectedly succeeded."
    let failurePath = artifactPath failureStdout
    assertThat (Path.GetDirectoryName failurePath = outputRoot) "The failed run used a different output root."

    assertThat
        (failureStderr.Contains("Simulator failed. Artifacts: " + failurePath, StringComparison.Ordinal))
        "The failure message did not report its artifact path."

    let errorLog = Path.Combine(failurePath, "error.log")
    assertThat (File.Exists errorLog && (FileInfo errorLog).Length > 0L) "The failed run has no error log."
    assertThat (File.ReadAllText sentinel = sentinelText) "The failed run changed an existing output file."
    printfn "PASS failed run records its path and error"

    let invalidRoot = Path.Combine(root, "file-instead-of-directory")
    File.WriteAllText(invalidRoot, sentinelText)
    let entriesBefore = Directory.GetFileSystemEntries root |> Set.ofArray
    let invalidCode, _, _ = launch [ "--output"; invalidRoot; "--verify" ] |> finish
    assertThat (invalidCode <> 0) "A file was accepted as an output root."
    assertThat (File.ReadAllText invalidRoot = sentinelText) "Invalid output root content changed."

    assertThat (Directory.GetFileSystemEntries root |> Set.ofArray = entriesBefore) "Invalid output created a run."

    printfn "PASS invalid output root preserves existing file"
    printfn "Simulator directory checks passed."
finally
    for run in started do
        if not run.child.HasExited then
            run.child.Kill(true)

        run.child.WaitForExit(5000) |> ignore
        run.child.Dispose()

    if Directory.Exists root then
        Directory.Delete(root, true)

    if defaultTemp.Exists then
        defaultTemp.Delete(true)
