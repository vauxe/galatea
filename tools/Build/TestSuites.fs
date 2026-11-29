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

let private reportFailure log =
    if File.Exists log then
        eprintfn "%s" (File.ReadAllText log)

    eprintfn "Full test log: %s" log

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

let run repo (projects: (string * Set<string>) list) (kinds: string list) =
    let directory = Path.Combine(repo, "artifacts", "test-results")
    Directory.CreateDirectory directory |> ignore
    printfn "Test reports and logs: %s" directory

    let failures = ResizeArray<string>()

    for kind in kinds do
        for project, available in projects do
            let label = $"{Path.GetFileNameWithoutExtension project}-{kind}"
            let report = Path.Combine(directory, label + ".xml")
            let log = Path.Combine(directory, label + ".log")
            File.Delete report
            File.Delete log

            if Set.contains kind available then
                printfn "Running %s..." label
                let timer = Stopwatch.StartNew()

                try
                    let code =
                        invoke
                            repo
                            project
                            [ "--filter-test-list"; kind; "--junit-summary"; report ]
                            (TimeSpan.FromMinutes 10.)
                            log

                    if code <> 0 then
                        failwithf "exit %d" code

                    let cases = XDocument.Load(report).Descendants(XName.Get "testcase") |> Seq.toArray

                    let has name (item: XElement) =
                        item.Element(XName.Get name) |> isNull |> not

                    let skipped = cases |> Array.filter (has "skipped") |> Array.length

                    if
                        cases.Length = 0
                        || cases |> Array.exists (fun item -> has "failure" item || has "error" item)
                    then
                        failwith "empty or failing test report"

                    printfn
                        "%s: %d passed, %d skipped (%.2fs)"
                        label
                        (cases.Length - skipped)
                        skipped
                        timer.Elapsed.TotalSeconds
                with failure ->
                    reportFailure log
                    failures.Add($"{label}: {failure.Message}")

    if failures.Count > 0 then
        let summary = String.concat Environment.NewLine failures
        failwith $"Failed test suites:{Environment.NewLine}{summary}"
