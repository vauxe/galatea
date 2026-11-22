module Galatea.App.OwnedProcessTests

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Expecto
open Galatea.App.Fixtures
open Galatea.App.Common
open Galatea.App.Tools

let private fixture test =
    task {
        if not (OperatingSystem.IsLinux()) then
            skiptest "Linux process ownership regression"

        return! withDirectory "galatea-owner-" test
    }

let private ownedTest name test =
    testCaseTask name (fun () -> fixture test)

let private ownedFor items name test =
    testCaseTask name (fun () ->
        task {
            for item in items do
                do! fixture (test item)
        })

let private launch directory script =
    let info =
        ProcessStartInfo("/bin/sh", WorkingDirectory = directory, UseShellExecute = false)

    info.ArgumentList.Add "-c"
    info.ArgumentList.Add script
    OwnedProcess.start info

let private waitFor label (predicate: unit -> bool) =
    task {
        let! ready = Galatea.TestSupport.TestWait.Until(predicate, 4000)
        Expect.isTrue ready label
    }

let private escape =
    "/usr/bin/setsid /bin/sh -c 'echo $$ > escaped.pid; /bin/sh -c \"echo \\$\\$ > leaf.pid; exec sleep 30\" & wait' </dev/null >/dev/null 2>&1 & "
    + "while [ ! -f release ]; do sleep 0.01; done; exit 17"

let private readPidFile path label =
    task {
        do! waitFor label (fun () -> File.Exists path && File.ReadAllText(path).Trim().Length > 0)
        return Int32.Parse(File.ReadAllText(path).Trim())
    }

let private descendants directory =
    task {
        let! escaped = readPidFile (Path.Combine(directory, "escaped.pid")) "descendant publishes its PID"
        let! leaf = readPidFile (Path.Combine(directory, "leaf.pid")) "descendant publishes its PID"
        return [ escaped; leaf ]
    }

let private expectReaped pids =
    for pid in pids do
        Expect.isFalse (Directory.Exists $"/proc/{pid}") "the owned descendant is reaped"

let tests =
    testList
        "owned processes"
        [ testList
              "integration"
              [ ownedTest "standard streams and command exit codes survive supervision" (fun directory ->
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
                            let! status = owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)
                            Expect.equal status 7 "the command status is separate from helper status"
                            let! outText = output
                            Expect.equal outText "out:payload" "stdout carries command bytes only"
                            let! errText = errors
                            Expect.equal errText "err:payload" "stderr remains separate"
                            Expect.isTrue owner.child.HasExited "completion joins the helper"
                        finally
                            owner.close ()
                    })
                ownedFor
                    [ false; true ]
                    "stop and natural exit reap escaped descendants and isolate terminal signals"
                    (fun natural directory ->
                        task {
                            let owner = launch directory escape

                            use unrelated =
                                new Process(StartInfo = ProcessStartInfo("/bin/sleep", "30", UseShellExecute = false))

                            Expect.isTrue (unrelated.Start()) "the unrelated process starts"

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! pids = descendants directory
                                            let stat = File.ReadAllText $"/proc/{owner.child.Id}/stat"
                                            let fields = stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')

                                            Expect.equal
                                                (Int32.Parse fields[3])
                                                owner.child.Id
                                                "the helper has its own terminal session"

                                            if natural then
                                                File.WriteAllText(Path.Combine(directory, "release"), "")
                                            else
                                                owner.stop ()

                                            let! code = owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)

                                            Expect.equal
                                                code
                                                (if natural then 17 else 137)
                                                "the actual command exit survives cleanup"

                                            expectReaped pids

                                            Expect.isFalse
                                                unrelated.HasExited
                                                "cleanup does not target another family"
                                        })
                                    (fun () ->
                                        Galatea.TestSupport.withAsyncCleanup
                                            (fun () -> task { owner.close () })
                                            (fun () ->
                                                task {
                                                    if not unrelated.HasExited then
                                                        unrelated.Kill()

                                                    return! Galatea.TestSupport.TestWait.Exit unrelated
                                                }))
                        })
                ownedFor
                    [ false; true ]
                    "cleanup rechecks adoption through deeply nested descendants"
                    (fun natural directory ->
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
                                        readPidFile
                                            (Path.Combine(directory, $"layer-{level}.pid"))
                                            "every generation starts before cleanup")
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

                                expectReaped pids
                            finally
                                owner.close ()
                        })
                ownedFor
                    [ false; true ]
                    "MCP stdio cleanup owns escaped descendants after server exit or disposal"
                    (fun natural directory ->
                        task {
                            let script = Path.Combine(directory, "server.sh")
                            File.WriteAllText(script, $"cd '{directory}'; printf 'ready\n'; {escape}")
                            let transport = McpStdioTransport.stdioTransport 1024 "/bin/sh" [ script ]

                            try
                                let! line = transport.receive().WaitAsync(TimeSpan.FromSeconds 5.)
                                Expect.equal line (Some "ready") "MCP receives unmodified server stdout"
                                let! pids = descendants directory

                                if natural then
                                    File.WriteAllText(Path.Combine(directory, "release"), "")
                                    let! eof = transport.receive().WaitAsync(TimeSpan.FromSeconds 5.)
                                    Expect.isNone eof "EOF follows owned cleanup"

                                transport.dispose ()
                                expectReaped pids
                            finally
                                transport.dispose ()
                        })
                ownedTest "MCP stdio disposal closes once with pending sends" (fun _ ->
                    task {
                        let transport =
                            McpStdioTransport.stdioTransport
                                (1024 * 1024)
                                "/bin/sh"
                                [ "-c"; "echo ready; exec sleep 30" ]

                        try
                            let! line = transport.receive().WaitAsync(TimeSpan.FromSeconds 5.)
                            Expect.equal line (Some "ready") "server holds stdin open without reading"

                            let blocked = transport.send (String('x', 1024 * 1024))
                            let queued = transport.send "{}"
                            Expect.isFalse queued.IsCompleted "the second write is queued"

                            do! Task.WhenAll(Task.Run transport.dispose, Task.Run transport.dispose)

                            for sending in [ blocked; queued ] do
                                let! stopped =
                                    task {
                                        try
                                            do! sending.WaitAsync(TimeSpan.FromSeconds 5.)
                                            return false
                                        with
                                        | :? IOException -> return true
                                        | :? ObjectDisposedException as failure ->
                                            return
                                                not (
                                                    String.Equals(
                                                        failure.ObjectName,
                                                        typeof<Threading.SemaphoreSlim>.FullName,
                                                        StringComparison.Ordinal
                                                    )
                                                )
                                    }

                                Expect.isTrue
                                    stopped
                                    "closing the connection releases the send without disposing its gate early"
                        finally
                            transport.dispose ()
                    })
                ownedTest "loss of the process owner reports unknown cleanup" (fun directory ->
                    task {
                        let owner = launch directory "echo $$; IFS= read -r ignored"

                        try
                            let! line = owner.child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                            let pid = line |> Option.ofObj |> Option.get |> Int32.Parse
                            use command = Process.GetProcessById pid
                            owner.child.Kill()
                            let! exited = Galatea.TestSupport.TestWait.ForExit(owner.child, 5000)
                            Expect.isTrue exited "the helper was forcibly killed"

                            do!
                                Galatea.TestSupport.throwsTask<exn>
                                    (fun () ->
                                        task {
                                            let! _ = owner.completion.WaitAsync(TimeSpan.FromSeconds 5.)
                                            return ()
                                        })
                                    "a missing cleanup report cannot become success"

                            Expect.throws (fun () -> owner.close ()) "the closer preserves unknown cleanup"
                            let! orphanedExited = Galatea.TestSupport.TestWait.ForExit(command, 5000)
                            Expect.isTrue orphanedExited "closing the fixture stdin lets its orphaned reader exit"
                        finally
                            try
                                owner.close ()
                            with _ ->
                                ()
                    })
                ownedTest "closing before startup and failed startup leave no process owner" (fun directory ->
                    task {
                        let owner = launch directory "exec sleep 30"
                        let pid = owner.child.Id
                        owner.close ()
                        owner.close ()
                        Expect.isFalse (Directory.Exists $"/proc/{pid}") "early closure joins the helper"

                        let info =
                            ProcessStartInfo(Path.Combine(directory, "missing"), UseShellExecute = false)

                        let failed = OwnedProcess.start info
                        let failedPid = failed.child.Id

                        do!
                            Galatea.TestSupport.throwsTask<exn>
                                (fun () ->
                                    task {
                                        let! _ = failed.completion.WaitAsync(TimeSpan.FromSeconds 5.)
                                        return ()
                                    })
                                "startup failure stays a failure"

                        Expect.throws (fun () -> failed.close ()) "cleanup reports the retained startup failure"
                        Expect.isFalse (Directory.Exists $"/proc/{failedPid}") "failed startup leaves no helper"
                    }) ] ]
