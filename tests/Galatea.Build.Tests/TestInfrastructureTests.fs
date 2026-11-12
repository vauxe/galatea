module Galatea.Build.TestInfrastructureTests

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Expecto
open Galatea.TestSupport

module private Native =
    [<DllImport("libc", EntryPoint = "setsid")>]
    extern int createSession()

let private start mode root =
    let info =
        ProcessStartInfo("dotnet", WorkingDirectory = root, UseShellExecute = false)

    for argument in [ Assembly.GetExecutingAssembly().Location; "--test-fixture"; mode; root ] do
        info.ArgumentList.Add argument

    info

let tryRun argv =
    match argv with
    | [| "--test-fixture"; mode; root |] ->
        if mode = "git" then
            Galatea.GitFixture.run root [ "init"; "-q" ]
            File.WriteAllText(Path.Combine(root, "tracked.txt"), "fixture")
            Galatea.GitFixture.run root [ "add"; "tracked.txt" ]

            Galatea.GitFixture.run
                root
                [ "-c"
                  "user.name=Fixture"
                  "-c"
                  "user.email=test@example.invalid"
                  "commit"
                  "-qm"
                  "fixture" ]

            Some 0
        elif mode = "pool" then
            let ready =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable waiting = 4

            runTests
                [||]
                (testList
                    "unit"
                    [ for index in 1..4 do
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
                          }) ])
            |> Some
        elif mode = "report" then
            runTests
                [| "--filter-test-list"
                   "unit"
                   "--junit-summary"
                   Path.Combine(root, "report.xml") |]
                (testList
                    "root"
                    [ testList "unit" [ testList "nested" [ testCase "one" ignore; testCase "two" ignore ] ]
                      testList "integration" [ testCase "excluded" (fun () -> failtest "wrong kind executed") ] ])
            |> Some
        elif mode = "reap" then
            use parent = Process.Start(start "orphan" root) |> nonNull

            if not (parent.WaitForExit 5000) then
                failwith "The orphaning parent did not exit."

            use orphan =
                Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid"))))

            File.WriteAllText(Path.Combine(root, "release"), "")

            if not (orphan.WaitForExit 5000) then
                failwith "The adopted exit was not reaped while the command remained alive."

            Some 0
        else
            if mode = "detached-child" && Native.createSession () < 0 then
                failwith "Could not detach the fixture child."

            use held =
                new FileStream(
                    Path.Combine(root, mode + ".lock"),
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None
                )

            if mode = "parent" || mode.StartsWith "orphan" then
                let childMode =
                    if mode = "orphan-detached" then
                        "detached-child"
                    else
                        "child"

                use child = Process.Start(start childMode root) |> nonNull
                File.WriteAllText(Path.Combine(root, "child.pid"), child.Id.ToString())

                if
                    not (
                        SpinWait.SpinUntil(
                            (fun () -> File.Exists(Path.Combine(root, childMode + ".ready"))),
                            TimeSpan.FromSeconds 5.
                        )
                    )
                then
                    failwith "The descendant did not become ready."

            Console.Out.Write "stdout-before-wait"
            Console.Error.Write "stderr-before-wait"
            File.WriteAllText(Path.Combine(root, mode + ".ready"), "")

            if not (mode.StartsWith "orphan") then
                SpinWait.SpinUntil((fun () -> File.Exists(Path.Combine(root, "release"))), TimeSpan.FromSeconds 30.)
                |> ignore

            Some 7
    | _ -> None

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-test-infrastructure-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        File.WriteAllText(Path.Combine(root, "release"), "")
        Directory.Delete(root, true)

let private temporaryAsync action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-test-infrastructure-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            File.WriteAllText(Path.Combine(root, "release"), "")
            Directory.Delete(root, true)
    }

let private readLog path =
    use stream =
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

    use reader = new StreamReader(stream)
    reader.ReadToEnd()

let tests =
    testList
        "test infrastructure"
        [ testList
              "unit"
              [ testCase "classification rejects focused tests before filtering"
                <| fun () ->
                    for focused in [ ftestCase "one" ignore; ftestList "nested" [ testCase "one" ignore ] ] do
                        let tree = testList "unit" [ focused ]
                        Expect.isError (testKinds tree) "focused tests cannot silently exclude regressions"
                        Expect.equal (runTests [| "--list-test-kinds" |] tree) 2 "discovery fails before execution"

                        Expect.equal
                            (runTests [| "--filter-test-list"; "unit" |] tree)
                            2
                            "filtering cannot hide focused tests"
                testCase "every case needs exactly one kind from its lists"
                <| fun () ->
                    let ordinary = testList "unit" [ testCase "ordinary" ignore ]

                    for bad in
                        [ testCase "unit appears only in the case name" ignore
                          testList "integraton" [ testCase "misspelled" ignore ]
                          testList "unit" [ testList "integration" [ testCase "ambiguous" ignore ] ] ] do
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

                    Expect.isError (testKinds (testList "unit" [])) "an empty suite is refused"
                testCase "kind selection preserves hierarchy and sequencing without substring matches"
                <| fun () ->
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
                        "the resource group remains serialized"
                testCase "discovery retains all kinds and never executes a test"
                <| fun () ->
                    let failIfRun () = failtest "discovery executed a test"

                    let tree =
                        testList
                            "root"
                            [ testList "unit.example" [ testCase "one" failIfRun ]
                              testList "group/integration" [ ptestCase "pending" failIfRun ]
                              testList "e2e" [ testCase "two" failIfRun ] ]

                    Expect.equal
                        (testKinds tree)
                        (Ok(set [ "unit"; "integration"; "e2e" ]))
                        "pending cases and separated labels remain discoverable" ]
          testList
              "integration"
              [ testCase "task tests leave workers available for their continuations"
                <| fun () ->
                    temporary (fun root ->
                        let command = start "pool" root
                        command.Environment["DOTNET_PROCESSOR_COUNT"] <- "1"
                        command.Environment["DOTNET_ThreadPool_ForceMinWorkerThreads"] <- "4"
                        command.Environment["DOTNET_ThreadPool_ForceMaxWorkerThreads"] <- "4"
                        let log = Path.Combine(root, "pool.log")
                        let code = TestSuites.runProcess command (TimeSpan.FromSeconds 10.) log
                        Expect.equal code 0 (File.ReadAllText log))

                testCase "XML reports preserve complete distinct names after kind selection"
                <| fun () ->
                    temporary (fun root ->
                        let log = Path.Combine(root, "report.log")

                        let code =
                            TestSuites.runProcess (start "report" root) (TimeSpan.FromSeconds 10.) log

                        Expect.equal code 0 (File.ReadAllText log)

                        let names =
                            XDocument.Load(Path.Combine(root, "report.xml")).Descendants(XName.Get "testcase")
                            |> Seq.map (fun item -> (item.Attribute(XName.Get "name") |> nonNull).Value)
                            |> Seq.sort
                            |> Seq.toList

                        Expect.equal
                            names
                            [ "root.unit.nested.one"; "root.unit.nested.two" ]
                            "deep names remain complete, distinct, and restricted to the selected kind")
                testCaseTask "process output reaches the log before exit and preserves a failed exit code"
                <| fun () ->
                    task {
                        do!
                            temporaryAsync (fun root ->
                                task {
                                    let log = Path.Combine(root, "output.log")

                                    let running =
                                        Task.Run(fun () ->
                                            TestSuites.runProcess (start "emit" root) (TimeSpan.FromSeconds 10.) log)

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! awaited1 =
                                                        Galatea.TestSupport.TestWait.Until(
                                                            (fun () ->
                                                                File.Exists log
                                                                && (let text = readLog log in

                                                                    text.Contains "stdout-before-wait"
                                                                    && text.Contains "stderr-before-wait")),
                                                            TimeSpan.FromSeconds 5.
                                                        )

                                                    Expect.isTrue
                                                        (awaited1)
                                                        "partial lines are durable while the test is blocked"

                                                    return
                                                        Expect.isFalse
                                                            running.IsCompleted
                                                            "the fixture has not exited"
                                                })
                                            (fun () ->
                                                task {
                                                    File.WriteAllText(Path.Combine(root, "release"), "")
                                                    let! _ = running.WaitAsync(TimeSpan.FromSeconds 15.)
                                                    return ()
                                                }))

                                    return Expect.equal running.Result 7 "nonzero exit codes are preserved"
                                })
                    }
                testCase "process deadlines retain logs and terminate descendants"
                <| fun () ->
                    temporary (fun root ->
                        let log = Path.Combine(root, "timeout.log")

                        Expect.throwsT<TimeoutException>
                            (fun () ->
                                TestSuites.runProcess (start "parent" root) (TimeSpan.FromSeconds 3.) log
                                |> ignore)
                            "a blocked fixture has a deadline"

                        Expect.stringContains (File.ReadAllText log) "before-wait" "diagnostics survive the timeout"

                        for mode in [ "parent"; "child" ] do
                            use released =
                                new FileStream(
                                    Path.Combine(root, mode + ".lock"),
                                    FileMode.Open,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isTrue released.CanWrite "both processes released their exclusive handles")
                testCase "command exit cleans descendants that retain output pipes"
                <| fun () ->
                    let modes =
                        if OperatingSystem.IsLinux() then
                            [ "orphan"; "orphan-detached" ]
                        else
                            [ "orphan" ]

                    for mode in modes do
                        temporary (fun root ->
                            let log = Path.Combine(root, "orphan.log")
                            let code = TestSuites.runProcess (start mode root) (TimeSpan.FromSeconds 10.) log
                            Expect.equal code 7 "the exited command's status survives descendant cleanup"
                            Expect.stringContains (File.ReadAllText log) "before-wait" "output remains available"

                            let childMode =
                                if mode = "orphan-detached" then
                                    "detached-child"
                                else
                                    "child"

                            use released =
                                new FileStream(
                                    Path.Combine(root, childMode + ".lock"),
                                    FileMode.Open,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isTrue released.CanWrite "the orphan released its exclusive handle before return")
                testCase "adopted exits are reaped while the command is still running"
                <| fun () ->
                    temporary (fun root ->
                        let log = Path.Combine(root, "reap.log")
                        let code = TestSuites.runProcess (start "reap" root) (TimeSpan.FromSeconds 10.) log
                        Expect.equal code 0 (File.ReadAllText log))
                testCase "Git fixtures ignore inherited configuration and repository overrides"
                <| fun () ->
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
                        let code = TestSuites.runProcess info (TimeSpan.FromSeconds 10.) log
                        Expect.equal code 0 (File.ReadAllText log)

                        Expect.isTrue
                            (Directory.Exists(Path.Combine(root, ".git")))
                            "the requested repository was initialized"

                        Expect.isFalse
                            (Directory.Exists(Path.Combine(root, "wrong-repository")))
                            "the inherited Git directory was ignored") ] ]
