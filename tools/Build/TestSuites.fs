module TestSuites

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Xml.Linq

let private results =
    lazy
        (let path =
            Path.Combine(ProcessRunner.repo, "artifacts", "test-results", Guid.NewGuid().ToString("N"))

         Directory.CreateDirectory path |> ignore
         printfn "Test reports and logs: %s" path
         path)

let private reportFailure log =
    if File.Exists log then
        use file = File.OpenRead log
        let bytes = Array.zeroCreate<byte>(int (min file.Length (32L * 1024L)))
        file.Position <- file.Length - int64 bytes.Length
        file.ReadExactly bytes
        eprintfn "%s" (Encoding.UTF8.GetString bytes)

    eprintfn "Test log: %s" log

let private invoke label arguments environment timeout =
    let log = Path.Combine(results.Value, label + ".log")

    try
        let code =
            (ProcessRunner.runLogged "dotnet" arguments environment timeout log).GetAwaiter().GetResult()

        if code <> 0 then
            failwithf "%s exited with %d." label code
    with _ ->
        // boundary: Include the bounded log tail in build diagnostics.
        reportFailure log
        reraise ()

let private targetPath =
    lazy
        (let project = "tests/Galatea.Tests/Galatea.Tests.fsproj"
         let output = Path.Combine(results.Value, "TargetPath.txt")

         invoke
             "TargetPath"
             [
                 "msbuild"
                 project
                 "-nologo"
                 "-getProperty:TargetPath"
                 "-getResultOutputFile:" + output
             ]
             []
             (TimeSpan.FromSeconds 30.)

         let path = (File.ReadAllText output).Trim()

         if not (Path.IsPathFullyQualified path && File.Exists path) then
             failwithf "Missing TargetPath for %s: %s" project path

         path)

let private checkReport (path: string) =
    let cases = XDocument.Load(path).Descendants(XName.Get "testcase") |> Seq.toArray

    let count name =
        cases
        |> Array.sumBy (fun item -> if isNull (item.Element(XName.Get name)) then 0 else 1)

    let skipped = count "skipped"
    let executed = cases.Length - skipped

    if executed = 0 || count "failure" <> 0 || count "error" <> 0 then
        failwith "empty or failing test report"

    executed, skipped

let private filtered label arguments environment timeout =
    let assembly = targetPath.Value
    let label = "Galatea.Tests-" + label
    let report = Path.Combine(results.Value, label + ".xml")
    printfn "Running %s..." label
    let timer = Stopwatch.StartNew()
    invoke label [ assembly; yield! arguments; "--junit-summary"; report ] environment timeout

    try
        let executed, skipped = checkReport report
        printfn "%s: %d passed, %d skipped (%.2fs)" label executed skipped timer.Elapsed.TotalSeconds
        executed, skipped
    with _ ->
        // boundary: Show test output even if the process succeeded but wrote an invalid report.
        reportFailure (Path.ChangeExtension(report, ".log"))
        reraise ()

let avatarAbi () =
    let name =
        "galatea.unit.terminal.native bridge rejects malformed asset tables before adapter selection"

    let executed, skipped =
        filtered "avatar-abi" [ "--run"; name ] [] (TimeSpan.FromSeconds 60.)

    if executed <> 1 || skipped <> 0 then
        failwithf
            "Expected the native asset-table ABI case to execute once, got %d executed and %d skipped."
            executed
            skipped

let terminalDevice () =
    filtered "device" [ "--filter"; "galatea.terminal.terminal device" ] [] (TimeSpan.FromSeconds 60.)
    |> ignore

let terminalLifecycle () =
    filtered
        "single-worker"
        [ "--filter"; "galatea.terminal.ui app.integration.lifecycle" ]
        [
            "DOTNET_PROCESSOR_COUNT", "1"
            "DOTNET_ThreadPool_ForceMinWorkerThreads", "1"
            "DOTNET_ThreadPool_ForceMaxWorkerThreads", "1"
        ]
        (TimeSpan.FromSeconds 30.)
    |> ignore

let run kinds =
    let failures = ResizeArray<string>()

    for kind in kinds do
        try
            filtered kind [ "--filter-test-list"; kind ] [] (TimeSpan.FromMinutes 10.)
            |> ignore
        with failure ->
            // boundary: Run the remaining kinds and report all failing suites together.
            failures.Add $"{kind}: {failure.Message}"

    if failures.Count > 0 then
        failwithf "Failed test suites:\n%s" (String.concat Environment.NewLine failures)
