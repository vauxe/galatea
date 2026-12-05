module Galatea.Build.TestInfrastructureTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Expecto
open Galatea.TestSupport

let private start mode root =
    let info =
        ProcessStartInfo("dotnet", WorkingDirectory = root, UseShellExecute = false)

    for argument in [ Environment.GetCommandLineArgs().[0]; "--test-fixture"; mode; root ] do
        info.ArgumentList.Add argument

    info

let tryRun argv =
    match argv with
    | args when AppContext.TryGetSwitch("Galatea.SkippedLifecycleFixture") = (true, true) ->
        testList "Galatea.Terminal.ui app" [ testList "integration" [ ptestCase "lifecycle" ignore ] ]
        |> runTests args
        |> Some
    | args when AppContext.TryGetSwitch("Galatea.TestSuiteFixture") = (true, true) ->
        let failed = testCase "fixture failure" (fun () -> failtest "intentional failure")

        runTests
            args
            (testList
                "fixture"
                [
                    testList "unit" [ failed ]
                    testList "integration" [ failed ]
                    testList "e2e" [ testCase "fixture success" ignore ]
                ])
        |> Some
    | [| "--test-fixture"; mode; root |] ->
        if mode = "git" then
            Galatea.GitFixture.run root [ "init"; "-q" ]
            File.WriteAllText(Path.Combine(root, "tracked.txt"), "fixture")
            Galatea.GitFixture.run root [ "add"; "tracked.txt" ]

            Galatea.GitFixture.run
                root
                [
                    "-c"
                    "user.name=Fixture"
                    "-c"
                    "user.email=test@example.invalid"
                    "commit"
                    "-qm"
                    "fixture"
                ]

            Some 0
        elif mode = "pool" then
            let ready =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable waiting = 4

            runTests
                [||]
                (testList
                    "unit"
                    [
                        for index in 1..4 do
                            testCaseTask (sprintf "async case %d" index) (fun () ->
                                task {
                                    if Interlocked.Decrement(&waiting) = 0 then
                                        ready.TrySetResult() |> ignore

                                    do! ready.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                                    let! result = Task.Run(fun () -> index)
                                    Expect.equal result index "all waiting cases permit application continuations"
                                })
                        testCaseAsync
                            "asynchronous cases still run"
                            (async {
                                let! result = Task.Run(fun () -> 5) |> Async.AwaitTask
                                Expect.equal result 5 "asynchronous code retains its result"
                            })
                    ])
            |> Some
        elif mode = "report" then
            runTests
                [|
                    "--filter-test-list"
                    "unit"
                    "--junit-summary"
                    Path.Combine(root, "report.xml")
                |]
                (testList
                    "root"
                    [
                        testList "unit" [ testList "nested" [ testCase "one" ignore; testCase "two" ignore ] ]
                        testList "integration" [ testCase "excluded" (fun () -> failtest "wrong kind executed") ]
                    ])
            |> Some
        elif mode = "noisy" then
            Console.WriteLine "log start"
            let line = String('x', 4095)

            for _ in 1..1024 do
                Console.WriteLine line

            Console.WriteLine "late stdout"
            Some 7
        else
            use _held =
                new FileStream(
                    Path.Combine(root, mode + ".lock"),
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None
                )

            if mode = "parent" then
                use child = Process.Start(start "child" root) |> nonNull

                if
                    not (
                        SpinWait.SpinUntil(
                            (fun () -> File.Exists(Path.Combine(root, "child.ready"))),
                            TimeSpan.FromSeconds 5.
                        )
                    )
                then
                    failwith "The descendant did not become ready."

            Console.Out.Write "stdout-before-wait"
            Console.Error.Write "stderr-before-wait"
            File.WriteAllText(Path.Combine(root, mode + ".ready"), "")

            SpinWait.SpinUntil((fun () -> File.Exists(Path.Combine(root, "release"))), TimeSpan.FromSeconds 30.)
            |> ignore

            Some 7
    | _ -> None

let private newTempRoot () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-test-infrastructure-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore
    root

let private cleanupRoot root =
    File.WriteAllText(Path.Combine(root, "release"), "")
    Directory.Delete(root, true)

let private temporary action =
    let root = newTempRoot ()

    try
        action root
    finally
        cleanupRoot root

let private temporaryAsync action =
    task {
        let root = newTempRoot ()

        try
            return! action root
        finally
            cleanupRoot root
    }

let private readLog path =
    use stream =
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

    use reader = new StreamReader(stream)
    reader.ReadToEnd()

let private assertLockReleased root mode message =
    task {
        let! released =
            TestWait.Until(
                (fun () ->
                    try
                        use lockFile =
                            new FileStream(
                                Path.Combine(root, mode + ".lock"),
                                FileMode.Open,
                                FileAccess.ReadWrite,
                                FileShare.None
                            )

                        lockFile.CanWrite
                    with :? IOException ->
                        false),
                TimeSpan.FromSeconds 2.
            )

        Expect.isTrue released message
    }

let private reports root name =
    Directory.GetFiles(Path.Combine(root, "artifacts", "test-results"), name, SearchOption.AllDirectories)
    |> Array.filter (fun path ->
        (Path.GetDirectoryName path |> nonNull)
        <> Path.Combine(root, "artifacts", "test-results"))

let private report root name = reports root name |> Array.exactlyOne

let tests =
    testList
        "test infrastructure"
        [
            testList
                "unit"
                [
                    testCase "classification rejects focused tests before filtering" (fun () ->
                        for focused in [ ftestCase "one" ignore; ftestList "nested" [ testCase "one" ignore ] ] do
                            let tree = testList "unit" [ focused ]
                            Expect.isError (testKinds tree) "focused tests cannot silently exclude regressions"
                            Expect.equal (runTests [| "--list-test-kinds" |] tree) 2 "discovery fails before execution"

                            Expect.equal
                                (runTests [| "--filter-test-list"; "unit" |] tree)
                                2
                                "filtering cannot hide focused tests")
                    testCase "reports require an executed case" (fun () ->
                        temporary (fun root ->
                            let path = Path.Combine(root, "report.xml")

                            let check cases =
                                File.WriteAllText(path, $"<testsuite>{cases}</testsuite>")
                                TestSuites.checkReport path

                            let skipped = "<testcase><skipped/></testcase>"

                            for cases in
                                [
                                    ""
                                    skipped
                                    "<testcase><error/></testcase>"
                                    "<testcase><failure/></testcase>"
                                ] do
                                Expect.throws (fun () -> check cases |> ignore) "invalid suite cannot pass CI"

                            Expect.equal (check ("<testcase/>" + skipped)) (1, 1, 0, 0) "only executed cases count"))
                    testCase "a missing test kind fails the target" (fun () ->
                        temporary (fun root ->
                            Expect.throwsC (fun () -> TestSuites.run root [] [ "e2e" ]) (fun error ->
                                Expect.stringContains error.Message "No suites discovered for 'e2e'." "required kind")))
                    testCase "project concurrency scales with processor count and stays bounded" (fun () ->
                        for processorCount, expected in [ 1, 1; 2, 1; 3, 1; 4, 2; 6, 3; 8, 4; 16, 4 ] do
                            Expect.equal
                                (TestSuites.maxParallelism processorCount)
                                expected
                                $"parallelism for {processorCount} processors")
                    testCase
                        "bounded project concurrency preserves artifacts and ordered failures across kinds"
                        (fun () ->
                            temporary (fun root ->
                                let kinds = [ "unit"; "integration"; "e2e" ]

                                let projects: TestSuites.Suite list =
                                    [
                                        for index in 0..7 ->
                                            {
                                                Project = $"Fixture{index}.fsproj"
                                                Assembly = $"Fixture{index}.dll"
                                                Kinds = Set.ofList kinds
                                            }
                                    ]

                                let bound = TestSuites.maxParallelism Environment.ProcessorCount
                                let stateLock = obj ()
                                let active = Array.zeroCreate<int> kinds.Length
                                let peaks = Array.zeroCreate<int> kinds.Length
                                let finished = Array.zeroCreate<int> kinds.Length

                                let invoke _ project arguments _ log =
                                    let kind, report =
                                        match arguments with
                                        | [ "--filter-test-list"; kind; "--junit-summary"; report ] -> kind, report
                                        | _ -> failtest "unexpected suite arguments"

                                    let kindIndex = List.findIndex ((=) kind) kinds

                                    let projectIndex =
                                        projects |> List.findIndex (fun suite -> suite.Assembly = project)

                                    lock stateLock (fun () ->
                                        for previous in 0 .. kindIndex - 1 do
                                            Expect.equal
                                                finished[previous]
                                                projects.Length
                                                "previous kinds have finished"

                                        active[kindIndex] <- active[kindIndex] + 1
                                        peaks[kindIndex] <- max peaks[kindIndex] active[kindIndex])

                                    try
                                        // Vary completion timing without waiting for another worker to start.
                                        Thread.SpinWait((projects.Length - projectIndex) * 10000)

                                        let failure = if projectIndex % 3 = 2 then "<failure/>" else ""

                                        File.WriteAllText(
                                            report,
                                            $"<testsuite><testcase>{failure}</testcase></testsuite>"
                                        )

                                        File.WriteAllText(log, $"{project}:{kind}:stdout\n{project}:{kind}:stderr\n")
                                        if projectIndex % 3 = 1 then 7 else 0
                                    finally
                                        lock stateLock (fun () ->
                                            active[kindIndex] <- active[kindIndex] - 1
                                            finished[kindIndex] <- finished[kindIndex] + 1)

                                let summary =
                                    try
                                        TestSuites.runWith invoke root (List.rev projects) kinds
                                        failtest "expected failed suites"
                                    with error ->
                                        error.Message

                                let expected =
                                    [
                                        "Failed test suites:"
                                        for kind in kinds do
                                            for index in 0..7 do
                                                match index % 3 with
                                                | 1 -> $"Fixture{index}-{kind}: exit 7"
                                                | 2 -> $"Fixture{index}-{kind}: empty or failing test report"
                                                | _ -> ()
                                    ]
                                    |> String.concat Environment.NewLine

                                Expect.equal
                                    summary
                                    expected
                                    "failures follow kind and project order, not completion order"

                                for peak in peaks do
                                    Expect.isTrue (1 <= peak && peak <= bound) "each kind obeys the concurrency bound"

                                Expect.equal finished (Array.create kinds.Length projects.Length) "all suites finish"

                                for kind in kinds do
                                    for index in 0..7 do
                                        let prefix = report root $"Fixture{index}-{kind}.xml"

                                        let cases = XDocument.Load(prefix).Descendants(XName.Get "testcase")
                                        let result = Seq.exactlyOne cases

                                        Expect.equal
                                            (result.Element(XName.Get "failure") |> isNull |> not)
                                            (index % 3 = 2)
                                            "every project keeps its own report"

                                        Expect.equal
                                            (File.ReadAllText(Path.ChangeExtension(prefix, ".log")))
                                            $"Fixture{index}.dll:{kind}:stdout\nFixture{index}.dll:{kind}:stderr\n"
                                            "every project keeps its complete log"))
                    testCase "setsid PATH lookup skips blank entries and unusable files" (fun () ->
                        if OperatingSystem.IsLinux() then
                            temporary (fun root ->
                                let writeExecutable directory =
                                    Directory.CreateDirectory directory |> ignore
                                    let path = Path.Combine(directory, "setsid")
                                    File.WriteAllText(path, "#!/bin/sh\n")
                                    File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
                                    path

                                writeExecutable root |> ignore
                                writeExecutable (Path.Combine(root, " ")) |> ignore
                                let blocked = writeExecutable (Path.Combine(root, "blocked"))
                                File.SetUnixFileMode(blocked, UnixFileMode.UserRead)
                                Directory.CreateDirectory(Path.Combine(root, "directory", "setsid")) |> ignore
                                let expected = writeExecutable (Path.Combine(root, "executable"))
                                let unusable = [ ""; " "; "blocked"; "directory"; "" ]

                                let search entries =
                                    TestProcess.findSetsidOnPath root (String.concat ":" entries)

                                Expect.isNone
                                    (search unusable)
                                    "blank entries, non-executable files and directories are skipped"

                                Expect.equal
                                    (search (unusable @ [ "./executable" ]))
                                    (Some expected)
                                    "the executable resolves to an absolute path")
                        else
                            skiptest "setsid PATH lookup requires Linux.")
                    testCaseTask
                        "polling stops at its deadline even when an asynchronous sample ignores cancellation"
                        (fun () ->
                            task {
                                let stalled =
                                    TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                                let mutable observed = CancellationToken.None

                                try
                                    let polling =
                                        waitUntil
                                            (TimeSpan.FromMilliseconds 200.)
                                            (fun token ->
                                                observed <- token
                                                stalled.Task)
                                            "sample deadline"

                                    do!
                                        throwsTask<AssertException>
                                            (fun () -> polling.WaitAsync(TimeSpan.FromSeconds 5.))
                                            "poll deadline"

                                    Expect.isTrue
                                        observed.IsCancellationRequested
                                        "the predicate received the deadline token"
                                finally
                                    stalled.TrySetResult true |> ignore
                            })

                    testCase "every case needs exactly one kind from its lists" (fun () ->
                        let ordinary = testList "unit" [ testCase "ordinary" ignore ]

                        for bad in
                            [
                                testCase "unit appears only in the case name" ignore
                                testList "integraton" [ testCase "misspelled" ignore ]
                                testList "unit" [ testList "integration" [ testCase "ambiguous" ignore ] ]
                            ] do
                            let tree = testList "root" [ ordinary; bad ]
                            Expect.isError (testKinds tree) "another valid case cannot hide an invalid classification"

                            Expect.equal
                                (runTests [| "--list-test-kinds" |] tree)
                                2
                                "discovery rejects the entire invalid suite"

                            Expect.equal
                                (runTests [| "--filter-test-list"; "unit" |] tree)
                                2
                                "selection cannot hide an unclassified case"

                        Expect.isError (testKinds (testList "unit" [])) "an empty suite is refused")
                    testCase "kind selection preserves hierarchy and sequencing without substring matches" (fun () ->
                        let intended =
                            testList "unit" [ testCase "integration in a case name" ignore ]
                            |> testSequencedGroup "shared"

                        let unrelated =
                            testList "community" [ testList "integration" [ testCase "other" ignore ] ]

                        let actual =
                            testList "root" [ intended; unrelated ]
                            |> selectKind "unit"
                            |> Test.toTestCodeList

                        Expect.equal actual.Length 1 "list substrings do not select another kind"

                        Expect.equal
                            actual.Head.name
                            [ "root"; "unit"; "integration in a case name" ]
                            "hierarchy remains intact"

                        Expect.equal
                            actual.Head.sequenced
                            (SynchronousGroup "shared")
                            "the resource group remains serialized")
                    testCase "discovery retains all kinds and never executes a test" (fun () ->
                        let failIfRun () = failtest "discovery executed a test"

                        let tree =
                            testList
                                "root"
                                [
                                    testList "unit.example" [ testCase "one" failIfRun ]
                                    testList "group/integration" [ ptestCase "pending" failIfRun ]
                                    testList "e2e" [ testCase "two" failIfRun ]
                                ]

                        Expect.equal
                            (testKinds tree)
                            (Ok(set [ "unit"; "integration"; "e2e" ]))
                            "pending cases and separated labels remain discoverable")
                ]
            testList
                "integration"
                [
                    testCaseTask "closing a test process kills background descendants after the leader exits"
                    <| fun () ->
                        task {
                            if (TestProcess.setsid ()).IsSome then
                                let info = ProcessStartInfo("/bin/sh")

                                for argument in [ "-c"; "sleep 20 & echo $!" ] do
                                    info.ArgumentList.Add argument

                                let owner = TestProcess.start info

                                let! pid =
                                    task {
                                        try
                                            let! line =
                                                owner.child.StandardOutput
                                                    .ReadLineAsync()
                                                    .WaitAsync(TimeSpan.FromSeconds 5.)

                                            let pid = Int32.Parse(nonNull line)

                                            let! exited =
                                                TestWait.Until(
                                                    (fun () -> owner.child.HasExited),
                                                    TimeSpan.FromSeconds 5.
                                                )

                                            Expect.isTrue exited "shell leader has exited before cleanup"
                                            return pid
                                        finally
                                            owner.close ()
                                    }

                                let stopped () =
                                    let stat = $"/proc/{pid}/stat"

                                    if not (File.Exists stat) then
                                        true
                                    else
                                        try
                                            let fields = (File.ReadAllText stat).Split ')'

                                            fields.Length > 1
                                            && fields[1].TrimStart().StartsWith("Z", StringComparison.Ordinal)
                                        with
                                        | :? FileNotFoundException
                                        | :? DirectoryNotFoundException
                                        | :? IOException -> true

                                let! stopped = TestWait.Until(stopped, TimeSpan.FromSeconds 5.)
                                Expect.isTrue stopped "background descendant cannot survive close"
                            else
                                skiptest "Process group cleanup requires Linux with an executable setsid."
                        }

                    testCase "App and Client independently require the target RID studio for AOT" (fun () ->
                        temporary (fun root ->
                            let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
                            let missingRid = "missing-" + Guid.NewGuid().ToString("N")

                            for project, target in
                                [
                                    "Galatea.App", "PrepareForBuild"
                                    "Galatea.Client", "PrepareForBuild"
                                    "Galatea.App", "PrepareForPublish"
                                ] do
                                let info = ProcessStartInfo("dotnet", WorkingDirectory = repo)

                                for arg in
                                    [
                                        "msbuild"
                                        "src/" + project
                                        "-t:" + target
                                        "-p:BuildProjectReferences=false"
                                        "-p:PublishAot=true"
                                        "-p:RuntimeIdentifier=" + missingRid
                                    ] do
                                    info.ArgumentList.Add arg

                                let log = Path.Combine(root, project + ".log")

                                Expect.notEqual
                                    (TestSuites.runProcess info (TimeSpan.FromSeconds 30.) log)
                                    0
                                    "missing AOT input"

                                Expect.stringContains
                                    (File.ReadAllText log)
                                    (missingRid + "/studio.bin")
                                    "target RID prerequisite"))
                    testCase "multiple requested build targets execute each action once" (fun () ->
                        temporary (fun root ->
                            let command = ProcessStartInfo("dotnet", WorkingDirectory = root)

                            for argument in
                                [
                                    (Path.Combine(AppContext.BaseDirectory, "Build.dll"))
                                    "--target"
                                    "doc-check"
                                    "doc-check"
                                ] do
                                command.ArgumentList.Add argument

                            let log = Path.Combine(root, "targets.log")

                            Expect.equal
                                (TestSuites.runProcess command (TimeSpan.FromSeconds 30.) log)
                                0
                                (File.ReadAllText log)

                            File.ReadAllLines log
                            |> Array.filter ((=) "==> doc-check")
                            |> fun lines -> Expect.hasLength lines 1 "shared target ran once"))

                    testCase "suite runner retains every report and summarizes the failed suites" (fun () ->
                        temporary (fun (root: string) ->
                            let assembly = Environment.GetCommandLineArgs().[0]
                            let fixtureDirectory = Path.Combine(root, "custom output")
                            Directory.CreateDirectory fixtureDirectory |> ignore
                            let source = Path.GetDirectoryName assembly |> nonNull

                            for file in Directory.EnumerateFiles source do
                                File.Copy(file, Path.Combine(fixtureDirectory, Path.GetFileName file))

                            let name = Path.GetFileNameWithoutExtension assembly
                            let configPath = Path.Combine(fixtureDirectory, name + ".runtimeconfig.json")

                            let config =
                                System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText configPath) |> nonNull

                            let runtime = nonNull config["runtimeOptions"]
                            let properties = nonNull runtime["configProperties"]
                            properties["Galatea.TestSuiteFixture"] <- true
                            File.WriteAllText(configPath, config.ToJsonString())

                            File.Copy(
                                Path.Combine(__SOURCE_DIRECTORY__, "../../global.json"),
                                Path.Combine(root, "global.json")
                            )

                            let projectDirectory =
                                Directory.CreateDirectory(Path.Combine(root, "tests", "Galatea.Terminal.Tests"))

                            let project =
                                Path.Combine(projectDirectory.FullName, "Galatea.Terminal.Tests.fsproj")

                            File.WriteAllText(
                                project,
                                $"<Project><PropertyGroup><TargetPath>{fixtureDirectory}/{name}.dll</TargetPath></PropertyGroup></Project>"
                            )

                            let projects = TestSuites.discover root [ project ]

                            let lifecycleReport =
                                Path.Combine(root, "artifacts/test-results/Galatea.Terminal.Tests-single-worker.xml")

                            File.WriteAllText(lifecycleReport, "<testsuite><testcase/></testsuite>")

                            Expect.throws
                                (fun () -> TestSuites.terminalLifecycle root)
                                "a filter matching zero cases must fail"

                            Expect.isEmpty
                                (XDocument
                                    .Load(report root "Galatea.Terminal.Tests-single-worker.xml")
                                    .Descendants(XName.Get "testcase"))
                                "Expecto wrote an empty replacement report"

                            Expect.stringContains
                                (File.ReadAllText lifecycleReport)
                                "<testcase/>"
                                "an older report remains untouched"

                            let kinds = [ "unit"; "integration"; "e2e" ]

                            let failure =
                                try
                                    TestSuites.run root projects kinds
                                    None
                                with error ->
                                    Some error.Message

                            let summary =
                                failure |> Option.defaultWith (fun () -> failtest "expected failed suites")

                            for kind in kinds do
                                let label = $"Galatea.Terminal.Tests-{kind}"
                                let failed = kind <> "e2e"

                                Expect.equal
                                    (summary.Contains label)
                                    failed
                                    "only failed suites appear in the summary"

                                let prefix = report root (label + ".xml")
                                let cases = XDocument.Load(prefix).Descendants(XName.Get "testcase")
                                let result = Seq.exactlyOne cases

                                Expect.equal
                                    (result.Element(XName.Get "failure") |> isNull |> not)
                                    failed
                                    "each suite wrote its result"

                                Expect.stringContains
                                    (File.ReadAllText(Path.ChangeExtension(prefix, ".log")))
                                    "EXPECTO!"
                                    "each suite wrote its log"

                            properties["Galatea.SkippedLifecycleFixture"] <- true
                            File.WriteAllText(configPath, config.ToJsonString())

                            Expect.throwsC (fun () -> TestSuites.terminalLifecycle root) (fun error ->
                                Expect.equal error.Message "empty or failing test report" "report rejected")

                            let skipped =
                                reports root "Galatea.Terminal.Tests-single-worker.xml"
                                |> Seq.collect (fun path -> XDocument.Load(path).Descendants(XName.Get "testcase"))
                                |> Seq.exactlyOne

                            Expect.isNotNull
                                (skipped.Element(XName.Get "skipped"))
                                "the matching lifecycle case was skipped"))
                    testCase "task tests leave workers available for their continuations" (fun () ->
                        temporary (fun root ->
                            let command = start "pool" root
                            command.Environment["DOTNET_PROCESSOR_COUNT"] <- "1"
                            command.Environment["DOTNET_ThreadPool_ForceMinWorkerThreads"] <- "4"
                            command.Environment["DOTNET_ThreadPool_ForceMaxWorkerThreads"] <- "4"
                            let log = Path.Combine(root, "pool.log")

                            Expect.equal
                                (TestSuites.runProcess command (TimeSpan.FromSeconds 10.) log)
                                0
                                (File.ReadAllText log)))
                    testCase "XML reports preserve complete distinct names after kind selection" (fun () ->
                        temporary (fun root ->
                            let log = Path.Combine(root, "report.log")

                            Expect.equal
                                (TestSuites.runProcess (start "report" root) (TimeSpan.FromSeconds 10.) log)
                                0
                                (File.ReadAllText log)

                            let names =
                                XDocument.Load(Path.Combine(root, "report.xml")).Descendants(XName.Get "testcase")
                                |> Seq.map (fun item -> (item.Attribute(XName.Get "name") |> nonNull).Value)
                                |> Seq.sort
                                |> Seq.toList

                            Expect.equal
                                names
                                [ "root.unit.nested.one"; "root.unit.nested.two" ]
                                "deep names remain complete, distinct, and restricted to the selected kind"))
                    testCaseTask
                        "process output reaches the log before exit and preserves a failed exit code"
                        (fun () ->
                            temporaryAsync (fun root ->
                                task {
                                    let log = Path.Combine(root, "output.log")

                                    let running =
                                        Task.Run(fun () ->
                                            TestSuites.runProcess (start "emit" root) (TimeSpan.FromSeconds 10.) log)

                                    do!
                                        withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! logged =
                                                        TestWait.Until(
                                                            (fun () ->
                                                                File.Exists log
                                                                && (let text = readLog log in

                                                                    text.Contains "stdout-before-wait"
                                                                    && text.Contains "stderr-before-wait")),
                                                            TimeSpan.FromSeconds 5.
                                                        )

                                                    Expect.isTrue
                                                        logged
                                                        "partial lines are durable while the test is blocked"

                                                    Expect.isFalse running.IsCompleted "the fixture has not exited"
                                                })
                                            (fun () ->
                                                task {
                                                    File.WriteAllText(Path.Combine(root, "release"), "")
                                                    let! _ = running.WaitAsync(TimeSpan.FromSeconds 15.)
                                                    return ()
                                                })

                                    Expect.equal running.Result 7 "nonzero exit codes are preserved"
                                }))
                    testCase "large process logs keep bounded head and tail and drain to the exit code" (fun () ->
                        temporary (fun root ->
                            let log = Path.Combine(root, "noisy.log")

                            Expect.equal
                                (TestSuites.runProcess (start "noisy" root) (TimeSpan.FromSeconds 10.) log)
                                7
                                "logging drains the process to completion"

                            Expect.isLessThan (FileInfo(log).Length) (1100L * 1024L) "retained output stays bounded"
                            let retained = File.ReadAllText log
                            Expect.stringStarts retained "log start" "keeps startup diagnostics"
                            Expect.stringContains retained "Test output limit exceeded" "marks incomplete output"
                            Expect.stringContains retained "late stdout" "keeps the final diagnostic"))
                    testCaseTask "process deadlines retain logs and terminate descendants" (fun () ->
                        temporaryAsync (fun root ->
                            task {
                                let log = Path.Combine(root, "timeout.log")

                                Expect.throwsT<TimeoutException>
                                    (fun () ->
                                        TestSuites.runProcess (start "parent" root) (TimeSpan.FromSeconds 3.) log
                                        |> ignore)
                                    "a blocked fixture has a deadline"

                                Expect.stringContains
                                    (File.ReadAllText log)
                                    "before-wait"
                                    "diagnostics survive the timeout"

                                for mode in [ "parent"; "child" ] do
                                    do! assertLockReleased root mode "both processes released their exclusive handles"
                            }))
                    testCase "Git fixtures ignore inherited configuration and repository overrides" (fun () ->
                        temporary (fun root ->
                            let config = Path.Combine(root, "external.gitconfig")

                            File.WriteAllText(
                                config,
                                "[commit]\n gpgsign = true\n[gpg]\n program = nonexistent-galatea-fixture-signer\n"
                            )

                            let info = start "git" root
                            info.Environment["GIT_CONFIG_GLOBAL"] <- config
                            info.Environment["GIT_CONFIG_SYSTEM"] <- config
                            info.Environment["GIT_DIR"] <- Path.Combine(root, "wrong-repository")
                            info.Environment["GIT_CONFIG_COUNT"] <- "1"
                            info.Environment["GIT_CONFIG_KEY_0"] <- "commit.gpgsign"
                            info.Environment["GIT_CONFIG_VALUE_0"] <- "true"
                            let log = Path.Combine(root, "git.log")

                            Expect.equal
                                (TestSuites.runProcess info (TimeSpan.FromSeconds 10.) log)
                                0
                                (File.ReadAllText log)

                            Expect.isTrue
                                (Directory.Exists(Path.Combine(root, ".git")))
                                "the requested repository was initialized"

                            Expect.isFalse
                                (Directory.Exists(Path.Combine(root, "wrong-repository")))
                                "the inherited Git directory was ignored"))
                ]
        ]
