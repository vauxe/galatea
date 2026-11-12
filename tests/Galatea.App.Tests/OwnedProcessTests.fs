module Galatea.App.OwnedProcessTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto

let private fixture test =
    task {
        if not (OperatingSystem.IsLinux()) then
            skiptest "Linux process ownership regression"

        let directory =
            Path.Combine(Path.GetTempPath(), "galatea-owner-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory directory |> ignore

        try
            return! test directory
        finally
            Directory.Delete(directory, true)
    }

let private launch directory script =
    let info =
        ProcessStartInfo("/bin/sh", WorkingDirectory = directory, UseShellExecute = false)

    info.ArgumentList.Add "-c"
    info.ArgumentList.Add script
    OwnedProcess.start info

let private waitFor label (predicate: unit -> bool) =
    task {
        let! awaited1 = Galatea.TestSupport.TestWait.Until((fun () -> predicate ()), 4000)
        return Expect.isTrue (awaited1) label
    }

let private escape =
    "/usr/bin/setsid /bin/sh -c 'echo $$ > escaped.pid; /bin/sh -c \"echo \\$\\$ > leaf.pid; exec sleep 30\" & wait' </dev/null >/dev/null 2>&1 & "
    + "while [ ! -f release ]; do sleep 0.01; done; exit 17"

let private descendants directory =
    task {
        let pids = ResizeArray<int>()

        for name in [ "escaped.pid"; "leaf.pid" ] do
            let path = Path.Combine(directory, name)

            do!
                waitFor "descendant publishes its PID" (fun () ->
                    File.Exists path && File.ReadAllText(path).Trim().Length > 0)

            pids.Add(Int32.Parse(File.ReadAllText(path).Trim()))

        return List.ofSeq pids
    }

let private expectReaped pids =
    for pid in pids do
        Expect.isFalse (Directory.Exists(sprintf "/proc/%d" pid)) "the owned descendant is reaped"

let tests =
    testList
        "owned processes"
        [ testList
              "integration"
              [ testCaseTask "standard streams and command exit codes survive supervision"
                <| fun () ->
                    task {
                        do!
                            fixture (fun directory ->
                                task {
                                    let owner =
                                        launch
                                            directory
                                            "IFS= read -r input; printf 'out:%s' \"$input\"; printf 'err:%s' \"$input\" >&2; exit 7"

                                    try
                                        let output = owner.child.StandardOutput.ReadToEndAsync()
                                        let errors = owner.child.StandardError.ReadToEndAsync()
                                        owner.child.StandardInput.WriteLine "payload"
                                        owner.child.StandardInput.Flush()
                                        let! awaited1 = owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)
                                        Expect.equal (awaited1) 7 "the command status is separate from helper status"
                                        let! awaited2 = output
                                        Expect.equal (awaited2) "out:payload" "stdout carries command bytes only"
                                        let! awaited3 = errors
                                        Expect.equal (awaited3) "err:payload" "stderr remains separate"
                                        return Expect.isTrue owner.child.HasExited "completion joins the helper"
                                    finally
                                        owner.close ()
                                })

                    }
                testCaseTask "stop and natural exit reap escaped descendants and isolate terminal signals"
                <| fun () ->
                    task {
                        for natural in [ false; true ] do
                            do!
                                fixture (fun directory ->
                                    task {
                                        let owner = launch directory escape

                                        use unrelated =
                                            new Process(
                                                StartInfo =
                                                    ProcessStartInfo("/bin/sleep", "30", UseShellExecute = false)
                                            )

                                        Expect.isTrue (unrelated.Start()) "the unrelated process starts"

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! pids = descendants directory

                                                        let stat =
                                                            File.ReadAllText(sprintf "/proc/%d/stat" owner.child.Id)

                                                        let fields =
                                                            stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')

                                                        Expect.equal
                                                            (Int32.Parse fields[3])
                                                            owner.child.Id
                                                            "the helper has its own terminal session"

                                                        if natural then
                                                            File.WriteAllText(Path.Combine(directory, "release"), "")
                                                        else
                                                            owner.stop ()

                                                        let! code =
                                                            owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)


                                                        Expect.equal
                                                            code
                                                            (if natural then 17 else 137)
                                                            "the actual command exit survives cleanup"

                                                        expectReaped pids

                                                        return
                                                            Expect.isFalse
                                                                unrelated.HasExited
                                                                "cleanup does not target another family"
                                                    })
                                                (fun () ->
                                                    task {
                                                        return!
                                                            (Galatea.TestSupport.withAsyncCleanup
                                                                (fun () -> task { return owner.close () })
                                                                (fun () ->
                                                                    task {
                                                                        if not unrelated.HasExited then
                                                                            unrelated.Kill()

                                                                        return!
                                                                            Galatea.TestSupport.TestWait.Exit(
                                                                                unrelated
                                                                            )

                                                                    }))
                                                    }))
                                    })

                    }
                testCaseTask "cleanup rechecks adoption through deeply nested descendants"
                <| fun () ->
                    task {
                        for natural in [ false; true ] do
                            do!
                                fixture (fun directory ->
                                    task {
                                        File.WriteAllText(
                                            Path.Combine(directory, "chain.sh"),
                                            "echo $$ > layer-$1.pid\nif [ \"$1\" -gt 0 ]; then /bin/sh \"$0\" \"$(($1 - 1))\" & wait; else exec sleep 30; fi\n"
                                        )

                                        let owner =
                                            launch
                                                directory
                                                "/usr/bin/setsid /bin/sh chain.sh 7 & while [ ! -f release ]; do sleep 0.01; done; exit 17"

                                        try
                                            let! pids =
                                                [ 0..7 ]
                                                |> List.map (fun level ->
                                                    task {
                                                        let path =
                                                            Path.Combine(directory, sprintf "layer-%d.pid" level)

                                                        do!
                                                            waitFor
                                                                "every generation starts before cleanup"
                                                                (fun () ->
                                                                    File.Exists path
                                                                    && File.ReadAllText(path).Trim().Length > 0)

                                                        return Int32.Parse(File.ReadAllText(path).Trim())
                                                    })
                                                |> Task.WhenAll

                                            if natural then
                                                File.WriteAllText(Path.Combine(directory, "release"), "")
                                            else
                                                owner.stop ()

                                            let! code = owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)

                                            Expect.equal
                                                code
                                                (if natural then 17 else 137)
                                                "root exit status survives repeated adoption"

                                            return expectReaped pids
                                        finally
                                            owner.close ()
                                    })

                    }
                testCaseTask "MCP stdio cleanup owns escaped descendants after server exit or disposal"
                <| fun () ->
                    task {
                        for natural in [ false; true ] do
                            do!
                                fixture (fun directory ->
                                    task {
                                        let script = Path.Combine(directory, "server.sh")

                                        File.WriteAllText(
                                            script,
                                            "cd '" + directory + "'; printf 'ready\n'; " + escape
                                        )

                                        let transport = McpStdioTransport.stdioTransport 1024 "/bin/sh" [ script ]

                                        try
                                            let! awaited6 = transport.receive().WaitAsync(TimeSpan.FromSeconds 5.)

                                            Expect.equal
                                                (awaited6)
                                                (Some "ready")
                                                "MCP receives unmodified server stdout"

                                            let! pids = descendants directory

                                            if natural then
                                                File.WriteAllText(Path.Combine(directory, "release"), "")
                                                let! awaited7 = transport.receive().WaitAsync(TimeSpan.FromSeconds 5.)

                                                Expect.isNone (awaited7) "EOF follows owned cleanup"

                                            transport.dispose ()
                                            return expectReaped pids
                                        finally
                                            transport.dispose ()
                                    })

                    }
                testCaseTask "loss of the process owner reports unknown cleanup"
                <| fun () ->
                    task {
                        do!
                            fixture (fun directory ->
                                task {
                                    let owner = launch directory "echo $$; IFS= read -r ignored"

                                    try
                                        let! awaited8 =
                                            owner.child.StandardOutput
                                                .ReadLineAsync()
                                                .WaitAsync(TimeSpan.FromSeconds 5.)

                                        let pid = awaited8 |> Option.ofObj |> Option.get |> Int32.Parse
                                        use command = Process.GetProcessById pid
                                        owner.child.Kill()
                                        let! awaited5 = Galatea.TestSupport.TestWait.ForExit(owner.child, 5000)
                                        Expect.isTrue (awaited5) "the helper was forcibly killed"

                                        do!
                                            (Galatea.TestSupport.throwsTask<exn>
                                                (fun () ->
                                                    task {
                                                        let! _ = owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)

                                                        return ()
                                                    })
                                                "a missing cleanup report cannot become success")

                                        Expect.throws (fun () -> owner.close ()) "the closer preserves unknown cleanup"
                                        let! awaited6 = Galatea.TestSupport.TestWait.ForExit(command, 5000)

                                        return
                                            Expect.isTrue
                                                (awaited6)
                                                "closing the fixture stdin lets its orphaned reader exit"
                                    finally
                                        try
                                            owner.close ()
                                        with _ ->
                                            ()
                                })

                    }
                testCaseTask "closing before startup and failed startup leave no process owner"
                <| fun () ->
                    task {
                        do!
                            fixture (fun directory ->
                                task {
                                    let owner = launch directory "exec sleep 30"
                                    let pid = owner.child.Id
                                    owner.close ()
                                    owner.close ()

                                    Expect.isFalse
                                        (Directory.Exists(sprintf "/proc/%d" pid))
                                        "early closure joins the helper"

                                    let info =
                                        ProcessStartInfo(Path.Combine(directory, "missing"), UseShellExecute = false)

                                    let failed = OwnedProcess.start info
                                    let pid = failed.child.Id

                                    do!
                                        (Galatea.TestSupport.throwsTask<exn>
                                            (fun () ->
                                                task {
                                                    let! _ = failed.completion.WaitAsync(TimeSpan.FromSeconds 5.)

                                                    return ()
                                                })
                                            "startup failure stays a failure")

                                    Expect.throws
                                        (fun () -> failed.close ())
                                        "cleanup reports the retained startup failure"

                                    return
                                        Expect.isFalse
                                            (Directory.Exists(sprintf "/proc/%d" pid))
                                            "failed startup leaves no helper"
                                })

                    } ] ]
