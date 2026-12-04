module TestSuites

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq

let runProcess (start: ProcessStartInfo) (timeout: TimeSpan) (log: string) =
    use file = new StreamWriter(log, false, AutoFlush = true)
    use writer = TextWriter.Synchronized file
    use deadline = new CancellationTokenSource(timeout)
    let owner = TestProcess.start start

    use _cleanup =
        { new IDisposable with
            member _.Dispose() = owner.close () }

    owner.child.StandardInput.Close()

    let copy (reader: StreamReader) =
        task {
            let buffer = Array.zeroCreate<char> 4096
            let mutable reading = true

            while reading do
                let! count = reader.ReadAsync(buffer.AsMemory(), deadline.Token)

                if count = 0 then
                    reading <- false
                else
                    writer.Write(buffer, 0, count)
        }

    try
        Task
            .WhenAll(
                [| copy owner.child.StandardOutput :> Task
                   copy owner.child.StandardError :> Task
                   owner.completion.WaitAsync(deadline.Token) :> Task |]
            )
            .GetAwaiter()
            .GetResult()

        owner.completion.GetAwaiter().GetResult()
    with error ->
        // boundary: Translate deadline cancellation to a suite timeout and propagate every other failure.
        if deadline.IsCancellationRequested then
            raise (TimeoutException($"Test process exceeded {timeout}.", error))
        else
            reraise ()

let private invoke repo (project: string) arguments timeout log =
    let start = ProcessStartInfo("dotnet", WorkingDirectory = repo)

    let assembly =
        Path.Combine(
            Path.GetDirectoryName project |> nonNull,
            "bin",
            "Debug",
            "net10.0",
            (Path.GetFileNameWithoutExtension project |> nonNull) + ".dll"
        )

    for argument in assembly :: arguments do
        start.ArgumentList.Add argument

    runProcess start timeout log

let private consoleLock = obj ()

let private reportFailure log =
    lock consoleLock (fun () ->
        if File.Exists log then
            eprintfn "%s" (File.ReadAllText log)

        eprintfn "Full test log: %s" log)

let discover repo (projects: string list) =
    let directory = Path.Combine(repo, "artifacts", "test-results")
    Directory.CreateDirectory directory |> ignore

    projects
    |> List.map (fun project ->
        let log =
            Path.Combine(directory, $"{Path.GetFileNameWithoutExtension project}-discovery.log")

        try
            let code =
                invoke repo project [ "--list-test-kinds" ] (TimeSpan.FromSeconds 30.) log

            if code <> 0 then
                failwithf "Test discovery failed for %s (exit %d)." project code

            let kinds =
                JsonSerializer.Deserialize<string[]>(File.ReadAllText log)
                |> nonNull
                |> Set.ofArray

            if Set.isEmpty kinds then
                failwithf "No test kinds were discovered for %s." project

            project, kinds
        with _ ->
            reportFailure log
            reraise ())

let internal checkReport requireExecuted (path: string) =
    let cases = XDocument.Load(path).Descendants(XName.Get "testcase") |> Seq.toArray

    let count name =
        cases
        |> Array.sumBy (fun item -> if isNull (item.Element(XName.Get name)) then 0 else 1)

    let skipped = count "skipped"
    let executed = cases.Length - skipped
    let failures, errors = count "failure", count "error"

    if
        cases.Length = 0
        || (requireExecuted && executed = 0)
        || failures <> 0
        || errors <> 0
    then
        failwith "empty or failing test report"

    executed, skipped, failures, errors

let terminalDevice repo =
    let directory = Path.Combine(repo, "artifacts", "test-results")
    Directory.CreateDirectory directory |> ignore

    let project =
        Path.Combine(repo, "tests", "Galatea.Terminal.Tests", "Galatea.Terminal.Tests.fsproj")

    let report = Path.Combine(directory, "Galatea.Terminal.Tests-device.xml")
    let log = Path.ChangeExtension(report, ".log") |> nonNull
    File.Delete report

    try
        let code =
            invoke
                repo
                project
                [ "--filter"; "Galatea.Terminal.terminal device"; "--junit-summary"; report ]
                (TimeSpan.FromSeconds 60.)
                log

        if code <> 0 then
            failwithf "Terminal device tests exited with %d." code

        let executed, _, failures, errors = checkReport true report
        printfn "Terminal device results: %d executed, %d failures, %d errors" executed failures errors
    with _ ->
        reportFailure log
        reraise ()

let internal maxParallelism processorCount = max 1 (min 4 (processorCount / 2))

let internal runWith invoke repo (projects: (string * Set<string>) list) (kinds: string list) =
    let directory = Path.Combine(repo, "artifacts", "test-results")
    Directory.CreateDirectory directory |> ignore
    lock consoleLock (fun () -> printfn "Test reports and logs: %s" directory)

    let failures = ResizeArray<string>()

    let projects = projects |> List.sortBy fst |> List.toArray

    let options =
        ParallelOptions(MaxDegreeOfParallelism = maxParallelism Environment.ProcessorCount)

    for kind in kinds do
        let results = Array.create projects.Length None

        Parallel.For(
            0,
            projects.Length,
            options,
            fun index ->
                let project, available = projects[index]
                let label = $"{Path.GetFileNameWithoutExtension project}-{kind}"
                let report = Path.Combine(directory, label + ".xml")
                let log = Path.Combine(directory, label + ".log")

                try
                    File.Delete report
                    File.Delete log

                    if Set.contains kind available then
                        lock consoleLock (fun () -> printfn "Running %s..." label)
                        let timer = Stopwatch.StartNew()

                        let code =
                            invoke
                                repo
                                project
                                [ "--filter-test-list"; kind; "--junit-summary"; report ]
                                (TimeSpan.FromMinutes 10.)
                                log

                        if code <> 0 then
                            failwithf "exit %d" code

                        let executed, skipped, _, _ = checkReport false report

                        lock consoleLock (fun () ->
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
        )
        |> ignore

        failures.AddRange(results |> Array.choose id)

    if failures.Count > 0 then
        let summary = String.concat Environment.NewLine failures
        failwith $"Failed test suites:{Environment.NewLine}{summary}"

let run repo projects kinds = runWith invoke repo projects kinds
