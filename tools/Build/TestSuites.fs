module TestSuites

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Galatea

let private runProcessAsync (start: ProcessStartInfo) (timeout: TimeSpan) (log: string) =
    task {
        use file = new StreamWriter(log, false, UTF8Encoding(false), AutoFlush = true)
        use deadline = new CancellationTokenSource(timeout)
        let owner = TestProcess.start start

        use _cleanup =
            { new IAsyncDisposable with
                member _.DisposeAsync() = ValueTask(owner.Close())
            }

        owner.Child.StandardInput.Close()

        let logLock = Lock()
        let mutable headRemaining = 1024 * 1024
        let tail = Array.zeroCreate<char> 8192
        let mutable tailEnd = 0
        let mutable tailCount = 0

        let record (buffer: char array) count =
            Sync.withLock logLock (fun () ->
                let headCount = min count headRemaining

                if headCount > 0 then
                    file.Write(buffer, 0, headCount)
                    headRemaining <- headRemaining - headCount

                let surplus = min (count - headCount) tail.Length

                if surplus > 0 then
                    let start = count - surplus
                    let first = min surplus (tail.Length - tailEnd)
                    Array.Copy(buffer, start, tail, tailEnd, first)
                    Array.Copy(buffer, start + first, tail, 0, surplus - first)
                    tailEnd <- (tailEnd + surplus) % tail.Length
                    tailCount <- min tail.Length (tailCount + surplus))

        let copy (reader: StreamReader) =
            task {
                let buffer = Array.zeroCreate<char> 4096
                let mutable reading = true

                while reading do
                    let! count = reader.ReadAsync(buffer.AsMemory(), deadline.Token)

                    if count = 0 then reading <- false else record buffer count
            }

        try
            try
                do!
                    Task.WhenAll(
                        [|
                            copy owner.Child.StandardOutput :> Task
                            copy owner.Child.StandardError :> Task
                            owner.Completion.WaitAsync(deadline.Token) :> Task
                        |]
                    )

                return! owner.Completion
            with error ->
                // boundary: Translate deadline cancellation to a suite timeout and propagate every other failure.
                if deadline.IsCancellationRequested then
                    return raise (TimeoutException($"Test process exceeded {timeout}.", error))
                else
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error
                    return raise error
        finally
            if tailCount > 0 then
                let first = (tailEnd + tail.Length - tailCount) % tail.Length
                let count = min tailCount (tail.Length - first)
                file.WriteLine()
                file.WriteLine("[Test output limit exceeded. Showing final output.]")
                file.Write(tail, first, count)
                file.Write(tail, 0, tailCount - count)
    }

let runProcess start timeout log =
    (runProcessAsync start timeout log).GetAwaiter().GetResult()

let private targetPath repo project log =
    let query = ProcessStartInfo("dotnet", WorkingDirectory = repo)
    let result = Path.GetTempFileName()

    try
        for arg in
            [
                "msbuild"
                project
                "-nologo"
                "-getProperty:TargetPath"
                "-getResultOutputFile:" + result
            ] do
            query.ArgumentList.Add arg

        if runProcess query (TimeSpan.FromSeconds 30.) log <> 0 then
            failwithf "Could not resolve TargetPath for %s." project

        let path = (File.ReadAllText result).Trim()

        if not (Path.IsPathFullyQualified path && File.Exists path) then
            failwithf "Missing TargetPath for %s: %s" project path

        path
    finally
        File.Delete result

let private invoke environment repo assembly arguments timeout log =
    let start = ProcessStartInfo("dotnet", WorkingDirectory = repo)

    for key, value in environment do
        start.Environment[key] <- value

    for argument in assembly :: arguments do
        start.ArgumentList.Add argument

    runProcessAsync start timeout log

let private consoleLock = Lock()

let private reportFailure log =
    Sync.withLock consoleLock (fun () ->
        if File.Exists log then
            use file = File.OpenRead log
            let bytes = Array.zeroCreate<byte>(int (min file.Length (32L * 1024L)))
            file.Position <- file.Length - int64 bytes.Length
            file.ReadExactly bytes
            eprintfn "%s" (Encoding.UTF8.GetString bytes)

        eprintfn "Test log: %s" log)

type Suite =
    {
        Project: string
        Assembly: string
        Kinds: Set<string>
    }

let private resultsDirectory repo =
    Path.Combine(repo, "artifacts", "test-results", Guid.NewGuid().ToString("N"))
    |> Directory.CreateDirectory
    |> _.FullName

let discover repo (projects: string list) =
    let directory = resultsDirectory repo

    projects
    |> List.map (fun project ->
        let log =
            Path.Combine(directory, $"{Path.GetFileNameWithoutExtension project}-discovery.log")

        try
            let assembly = targetPath repo project log

            let code =
                (invoke [] repo assembly [ "--list-test-kinds" ] (TimeSpan.FromSeconds 30.) log)
                    .GetAwaiter()
                    .GetResult()

            if code <> 0 then
                failwithf "Test discovery failed for %s (exit %d)." project code

            use file = File.OpenRead log
            use document = JsonDocument.Parse file

            let kinds =
                document.RootElement.EnumerateArray()
                |> Seq.map (fun value -> value.GetString() |> nonNull)
                |> Set.ofSeq

            if Set.isEmpty kinds then
                failwithf "No test kinds were discovered for %s." project

            {
                Project = project
                Assembly = assembly
                Kinds = kinds
            }
        with _ ->
            reportFailure log
            reraise ())

let internal checkReport (path: string) =
    let cases = XDocument.Load(path).Descendants(XName.Get "testcase") |> Seq.toArray

    let count name =
        cases
        |> Array.sumBy (fun item -> if isNull (item.Element(XName.Get name)) then 0 else 1)

    let skipped = count "skipped"
    let executed = cases.Length - skipped
    let failures, errors = count "failure", count "error"

    if executed = 0 || failures <> 0 || errors <> 0 then
        failwith "empty or failing test report"

    executed, skipped, failures, errors

let private filtered repo suite label arguments environment timeout verify =
    let directory = resultsDirectory repo

    let project = Path.Combine(repo, "tests", suite, suite + ".fsproj")

    let report = Path.Combine(directory, $"{suite}-{label}.xml")
    let log = Path.ChangeExtension(report, ".log")

    try
        let code =
            (invoke
                environment
                repo
                (targetPath repo project log)
                (arguments @ [ "--junit-summary"; report ])
                timeout
                log)
                .GetAwaiter()
                .GetResult()

        if code <> 0 then
            failwithf "%s tests exited with %d." label code

        let executed, skipped, _, _ = checkReport report
        verify executed skipped
        printfn "%s: %d executed, %d skipped" label executed skipped
    with _ ->
        reportFailure log
        reraise ()

let private filteredTerminal repo label filter environment timeout =
    filtered repo "Galatea.Terminal.Tests" label [ "--filter"; filter ] environment timeout (fun _ _ -> ())

let avatarAbi repo =
    let name =
        "Galatea.App.avatar.unit.native bridge rejects malformed asset tables before adapter selection"

    filtered
        repo
        "Galatea.App.Tests"
        "avatar-abi"
        [ "--run"; name ]
        []
        (TimeSpan.FromSeconds 60.)
        (fun executed skipped ->
            if executed <> 1 || skipped <> 0 then
                failwithf
                    "Expected the native asset-table ABI case to execute once, got %d executed and %d skipped."
                    executed
                    skipped)

let terminalDevice repo =
    filteredTerminal repo "device" "Galatea.Terminal.terminal device" [] (TimeSpan.FromSeconds 60.)

let terminalLifecycle repo =
    filteredTerminal
        repo
        "single-worker"
        "Galatea.Terminal.ui app.integration.lifecycle"
        [
            "DOTNET_PROCESSOR_COUNT", "1"
            "DOTNET_ThreadPool_ForceMinWorkerThreads", "1"
            "DOTNET_ThreadPool_ForceMaxWorkerThreads", "1"
        ]
        (TimeSpan.FromSeconds 30.)

let internal maxParallelism processorCount = max 1 (min 4 (processorCount / 2))

let private runAsync invoke repo (projects: Suite list) (kinds: string list) =
    task {
        let directory = resultsDirectory repo
        Sync.withLock consoleLock (fun () -> printfn "Test reports and logs: %s" directory)

        let failures = ResizeArray<string>()

        let projects = projects |> List.sortBy _.Project |> List.toArray

        let options =
            ParallelOptions(MaxDegreeOfParallelism = maxParallelism Environment.ProcessorCount)

        for kind in kinds do
            let suites = projects |> Array.filter (fun suite -> suite.Kinds.Contains kind)

            if suites.Length = 0 then
                failures.Add $"No suites discovered for '{kind}'."

            let results = Array.create suites.Length None

            do!
                Parallel.ForEachAsync(
                    seq { 0 .. suites.Length - 1 },
                    options,
                    fun index _ ->
                        ValueTask(
                            task {
                                let suite = suites[index]
                                let label = $"{Path.GetFileNameWithoutExtension suite.Project}-{kind}"
                                let report = Path.Combine(directory, label + ".xml")
                                let log = Path.Combine(directory, label + ".log")

                                try
                                    Sync.withLock consoleLock (fun () -> printfn "Running %s..." label)
                                    let timer = Stopwatch.StartNew()

                                    let! code =
                                        invoke
                                            repo
                                            suite.Assembly
                                            [ "--filter-test-list"; kind; "--junit-summary"; report ]
                                            (TimeSpan.FromMinutes 10.)
                                            log

                                    if code <> 0 then
                                        failwithf "exit %d" code

                                    let executed, skipped, _, _ = checkReport report

                                    Sync.withLock consoleLock (fun () ->
                                        printfn
                                            "%s: %d passed, %d skipped (%.2fs)"
                                            label
                                            executed
                                            skipped
                                            timer.Elapsed.TotalSeconds)
                                with failure ->
                                    // boundary: Preserve suite diagnostics and collect failures while the remaining suites finish.
                                    reportFailure log
                                    results[index] <- Some $"{label}: {failure.Message}"
                            }
                        )
                )

            failures.AddRange(results |> Array.choose id)

        if failures.Count > 0 then
            let summary = String.concat Environment.NewLine failures
            failwith $"Failed test suites:{Environment.NewLine}{summary}"
    }

let internal runWith invoke repo projects kinds =
    (runAsync invoke repo projects kinds).GetAwaiter().GetResult()

let run repo projects kinds = runWith (invoke []) repo projects kinds
