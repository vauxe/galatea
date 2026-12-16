module TestSuites

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Galatea

let private consoleGate = Lock()

let private wait (work: Task<'T>) = work.GetAwaiter().GetResult()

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
    task {
        let log = Path.Combine(results.Value, label + ".log")

        try
            let! code = ProcessRunner.runLogged "dotnet" arguments environment timeout log

            if code <> 0 then
                failwithf "%s exited with %d." label code
        with error ->
            // boundary: Include the bounded log tail in build diagnostics.
            Sync.withLock consoleGate (fun () -> reportFailure log)
            Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error
    }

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
         |> wait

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
    task {
        let assembly = targetPath.Value
        let label = "Galatea.Tests-" + label
        let report = Path.Combine(results.Value, label + ".xml")
        Sync.withLock consoleGate (fun () -> printfn "Running %s..." label)
        let timer = Stopwatch.StartNew()
        do! invoke label [ assembly; yield! arguments; "--junit-summary"; report ] environment timeout

        let executed, skipped =
            try
                checkReport report
            with _ ->
                // boundary: Show test output even if the process succeeded but wrote an invalid report.
                Sync.withLock consoleGate (fun () -> reportFailure (Path.ChangeExtension(report, ".log")))
                reraise ()

        Sync.withLock consoleGate (fun () ->
            printfn "%s: %d passed, %d skipped (%.2fs)" label executed skipped timer.Elapsed.TotalSeconds)

        return executed, skipped
    }

let avatarAbi () =
    let cases =
        [
            "galatea.unit.terminal.native bridge rejects malformed asset tables before adapter selection"
            "galatea.unit.terminal.native supersampling aligns fractional targets and refuses over-budget grids"
            "galatea.unit.terminal.avatar frame and material descriptors match the native stencil ABI"
            "galatea.unit.terminal.head axes preserve roll and remove scale and shear with a stable degenerate fallback"
            "galatea.unit.terminal.fringe partition preserves PMX ranges and excludes hats headphones tails and alpha decals"
            "galatea.unit.terminal.behind-face hidden brow cannot consume stencil or bleed over visible brow behind fringe"
            "galatea.unit.terminal.character LUT and Kitty glow preserve exact background picking across all outputs"
            "galatea.unit.vrm.GPU MToon preserves signed shade shifts and the full ramp width"
            "galatea.unit.vrm.GPU Studio MToon face and hair keep authored shade color in cast shadows"
            "galatea.unit.vrm.GPU policies preserve identity, cutoff, queue order and depth across both blend alpha ranges"
            "galatea.unit.vrm.GPU Blend overlays cast no shadow-map blockers"
            "galatea.unit.vrm.GPU authored compositing suppresses spatial hair shadows for face, skin and eyes"
        ]

    let executed, skipped =
        filtered "avatar-abi" ("--run" :: cases) [] (TimeSpan.FromSeconds 60.) |> wait

    if executed < cases.Length || skipped <> 0 then
        failwithf
            "Expected at least %d native avatar ABI cases with no skips, got %d executed and %d skipped."
            cases.Length
            executed
            skipped

let terminalDevice () =
    filtered "device" [ "--filter"; "galatea.terminal.terminal device" ] [] (TimeSpan.FromSeconds 60.)
    |> wait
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
    |> wait
    |> ignore

let private installLock () =
    let profile = Path.Combine(results.Value, "install-home")
    let root = Directory.CreateDirectory(Path.Combine(profile, ".local/share/galatea"))
    let path = Path.Combine(root.FullName, "install.lock")
    let switching = root.CreateSubdirectory("version-switching")
    use lease = File.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None)

    try
        Build.LocalInstall.install profile (fun _ -> failwith "Concurrent publish started.")
        failwith "Concurrent install succeeded."
    with :? IOException ->
        if
            not (Directory.Exists switching.FullName)
            || root.GetDirectories(".stage-*").Length <> 0
        then
            failwith "Concurrent install touched staging or version directories."

let run kinds =
    if List.contains "unit" kinds then
        installLock ()

    let runKind kind =
        task {
            try
                let! _ = filtered kind [ "--filter-test-list"; kind ] [] (TimeSpan.FromMinutes 10.)
                return None
            with failure ->
                // boundary: Collect every suite failure in request order after all children exit.
                return Some $"{kind}: {failure.Message}"
        }

    let outcomes =
        match kinds with
        | [] -> [||]
        | [ kind ] -> [| runKind kind |> wait |]
        | _ ->
            results.Force() |> ignore
            targetPath.Force() |> ignore
            kinds |> List.map runKind |> Task.WhenAll |> wait

    let failures = Array.choose id outcomes

    if failures.Length > 0 then
        failwithf "Failed test suites:\n%s" (String.concat Environment.NewLine failures)
