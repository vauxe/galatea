#load "Runner.fsx"

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open Runner

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let script = Path.Combine(__SOURCE_DIRECTORY__, "tests.fsx")
let args = fsi.CommandLineArgs |> Array.skip 1

if args.Length > 0 && args[0] = "worker" then
    match args[1] with
    | "solve" ->
        // This worker validates graders. The scripted provider never writes artifacts directly.
        let workspace = Directory.GetCurrentDirectory()
        let taskName = Directory.GetParent(workspace).Parent.Name

        let total name =
            use source = JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, name)))
            source.RootElement.EnumerateArray() |> Seq.sumBy _.GetInt32()

        if File.Exists(Path.Combine(workspace, "Pricing.fsx")) then
            File.WriteAllText(
                Path.Combine(workspace, "Pricing.fsx"),
                "let total (prices: float list) = List.sum prices\n"
            )
        elif File.Exists(Path.Combine(workspace, "people.csv")) then
            File.WriteAllText(
                Path.Combine(workspace, "people.json"),
                "[{\"name\":\"张三\",\"age\":28},{\"name\":\"Alice\",\"age\":31}]"
            )
        elif taskName = "interrupted-summary" then
            use source =
                JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, "numbers.json")))

            let numbers =
                source.RootElement.EnumerateArray() |> Seq.map _.GetInt32() |> Seq.toArray

            File.WriteAllText(
                Path.Combine(workspace, "summary.json"),
                JsonSerializer.Serialize
                    {| count = numbers.Length
                       sum = Array.sum numbers
                       maximum = Array.max numbers |}
            )
        elif taskName = "delegated-totals" then
            let east = total "east.json"
            let west = total "west.json"

            for side, value in [ "east", east; "west", west ] do
                File.WriteAllText(
                    Path.Combine(workspace, side + ".total.json"),
                    JsonSerializer.Serialize {| source = side; sum = value |}
                )

            File.WriteAllText(
                Path.Combine(workspace, "combined.json"),
                JsonSerializer.Serialize
                    {| east = east
                       west = west
                       total = east + west |}
            )
        else
            File.WriteAllText(Path.Combine(workspace, "totals.json"), "{\"east\":40,\"west\":25,\"combined\":65}")
    | "lie" -> printfn "All tasks completed successfully."
    | "flood" ->
        let text = String('x', 8192)

        for _ in 1..160 do
            Console.Out.Write text
            Console.Error.Write text
    | "hang" -> System.Threading.Thread.Sleep 30000
    | _ -> exit 3
else
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-eval-tests-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    let assertThat condition message =
        if not condition then
            failwith message

    let executor mode =
        { name = "test-worker"
          model = "scripted"
          reasoning = "none"
          measurement = "harness"
          capabilities = [| "restart"; "delegation" |]
          platforms = [||]
          command = [| "dotnet"; "fsi"; script; "--"; "worker"; mode |]
          environment = Dictionary() }

    try
        for name in
            [ "repository-fix"
              "csv-to-json"
              "independent-totals"
              "interrupted-summary"
              "delegated-totals" ] do
            let taskDirectory = Path.Combine(repo, "eval", "tasks", name)
            let failed = runTrial repo root (executor "lie") taskDirectory 1
            assertThat (failed.status = "failed") (name + ": a success claim without the artifact must fail")
            let passed = runTrial repo root (executor "solve") taskDirectory 2
            assertThat (passed.status = "passed") (name + ": corrected artifact must pass: " + passed.reason)

            assertThat
                (passed.definitionDigest = failed.definitionDigest)
                "Both trials must use the same task snapshot."

            assertThat
                (not passed.inputTokens.HasValue && not passed.cost.HasValue)
                "Unknown measurements must remain null."

            printfn "PASS artifact grading: %s" name

        let taskDirectory = Path.Combine(repo, "eval", "tasks", "csv-to-json")

        let unavailable =
            { executor "solve" with
                platforms = [| "unsupported-os" |] }

        let unsupported = runTrial repo root unavailable taskDirectory 3

        assertThat
            (unsupported.status = "unsupported" && not unsupported.executor.exitCode.HasValue)
            "Unsupported runs must not start."

        let broken =
            { executor "solve" with
                command = [| Path.Combine(root, "nonexistent-executor") |] }

        let error = runTrial repo root broken taskDirectory 4
        assertThat (error.status = "error") "Infrastructure failure is not an ordinary failed task."
        printfn "PASS unsupported and infrastructure outcomes"

        let flood =
            runProcess root (executor "flood").command [] "" 30 (Path.Combine(root, "flood"))

        assertThat
            (flood.exitCode = Nullable 0 && flood.outputTruncated)
            "Both pipes must drain beyond the capture limit."

        assertThat ((FileInfo(Path.Combine(root, "flood.stdout"))).Length = 1_048_576L) "stdout must stay bounded."
        assertThat ((FileInfo(Path.Combine(root, "flood.stderr"))).Length = 1_048_576L) "stderr must stay bounded."

        let timeout =
            runProcess root (executor "hang").command [] "" 2 (Path.Combine(root, "hang"))

        assertThat
            (timeout.timedOut && timeout.elapsedMs < 12000L)
            "A deadline must stop waiting and terminate the child."

        printfn "PASS bounded capture and deadline"

        let copy = Path.Combine(root, "changed-definition")
        copyTree taskDirectory copy
        let before = directoryDigest copy
        File.AppendAllText(Path.Combine(copy, "grade.fsx"), "\n// changed grader\n")
        assertThat (directoryDigest copy <> before) "Changing the grader must change the task digest."
        let mutable duplicateRefused = false

        try
            runTrial repo root (executor "solve") taskDirectory 2 |> ignore
        with :? ArgumentException ->
            duplicateRefused <- true

        assertThat duplicateRefused "A new run must not overwrite prior evidence."
        printfn "PASS evidence identity and preservation"
        printfn "Evaluation runner checks passed."
    finally
        Directory.Delete(root, true)
