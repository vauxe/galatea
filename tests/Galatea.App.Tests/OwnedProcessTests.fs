module Galatea.App.OwnedProcessTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto

let private fixture test =
    if not (OperatingSystem.IsLinux()) then
        skiptest "Linux process ownership regression"

    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-owner-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        test directory
    finally
        Directory.Delete(directory, true)

let private launch directory script =
    let info =
        ProcessStartInfo("/bin/sh", WorkingDirectory = directory, UseShellExecute = false)

    info.ArgumentList.Add "-c"
    info.ArgumentList.Add script
    OwnedProcess.start info

let private waitFor label (predicate: unit -> bool) =
    Expect.isTrue (SpinWait.SpinUntil((fun () -> predicate ()), 4000)) label

let private escape =
    "/usr/bin/setsid /bin/sh -c 'echo $$ > escaped.pid; /bin/sh -c \"echo \\$\\$ > leaf.pid; exec sleep 30\" & wait' </dev/null >/dev/null 2>&1 & "
    + "while [ ! -f release ]; do sleep 0.01; done; exit 17"

let private descendants directory =
    [ "escaped.pid"; "leaf.pid" ]
    |> List.map (fun name ->
        let path = Path.Combine(directory, name)
        waitFor "descendant publishes its PID" (fun () -> File.Exists path && File.ReadAllText(path).Trim().Length > 0)
        Int32.Parse(File.ReadAllText(path).Trim()))

let private expectReaped pids =
    for pid in pids do
        Expect.isFalse (Directory.Exists(sprintf "/proc/%d" pid)) "the owned descendant is reaped"

let tests =
    testList
        "owned processes"
        [ testList
              "integration"
              [ testCase "standard streams and command exit codes survive supervision"
                <| fun () ->
                    fixture (fun directory ->
                        let owner =
                            launch
                                directory
                                "IFS= read -r input; printf 'out:%s' \"$input\"; printf 'err:%s' \"$input\" >&2; exit 7"

                        try
                            let output = owner.child.StandardOutput.ReadToEndAsync()
                            let errors = owner.child.StandardError.ReadToEndAsync()
                            owner.child.StandardInput.WriteLine "payload"
                            owner.child.StandardInput.Flush()

                            Expect.equal
                                (owner.completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult())
                                7
                                "the command status is separate from helper status"

                            Expect.equal
                                (output.GetAwaiter().GetResult())
                                "out:payload"
                                "stdout carries command bytes only"

                            Expect.equal (errors.GetAwaiter().GetResult()) "err:payload" "stderr remains separate"
                            Expect.isTrue owner.child.HasExited "completion joins the helper"
                        finally
                            owner.close ())
                testCase "stop and natural exit reap escaped descendants and isolate terminal signals"
                <| fun () ->
                    for natural in [ false; true ] do
                        fixture (fun directory ->
                            let owner = launch directory escape

                            use unrelated =
                                new Process(StartInfo = ProcessStartInfo("/bin/sleep", "30", UseShellExecute = false))

                            Expect.isTrue (unrelated.Start()) "the unrelated process starts"

                            try
                                let pids = descendants directory
                                let stat = File.ReadAllText(sprintf "/proc/%d/stat" owner.child.Id)
                                let fields = stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')

                                Expect.equal
                                    (Int32.Parse fields[3])
                                    owner.child.Id
                                    "the helper has its own terminal session"

                                if natural then
                                    File.WriteAllText(Path.Combine(directory, "release"), "")
                                else
                                    owner.stop ()

                                let code =
                                    owner.completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

                                Expect.equal
                                    code
                                    (if natural then 17 else 137)
                                    "the actual command exit survives cleanup"

                                expectReaped pids
                                Expect.isFalse unrelated.HasExited "cleanup does not target another family"
                            finally
                                try
                                    owner.close ()
                                finally
                                    if not unrelated.HasExited then
                                        unrelated.Kill()

                                    unrelated.WaitForExit())
                testCase "cleanup rechecks adoption through deeply nested descendants"
                <| fun () ->
                    for natural in [ false; true ] do
                        fixture (fun directory ->
                            File.WriteAllText(
                                Path.Combine(directory, "chain.sh"),
                                "echo $$ > layer-$1.pid\nif [ \"$1\" -gt 0 ]; then /bin/sh \"$0\" \"$(($1 - 1))\" & wait; else exec sleep 30; fi\n"
                            )

                            let owner =
                                launch
                                    directory
                                    "/usr/bin/setsid /bin/sh chain.sh 7 & while [ ! -f release ]; do sleep 0.01; done; exit 17"

                            try
                                let pids =
                                    [ 0..7 ]
                                    |> List.map (fun level ->
                                        let path = Path.Combine(directory, sprintf "layer-%d.pid" level)

                                        waitFor "every generation starts before cleanup" (fun () ->
                                            File.Exists path && File.ReadAllText(path).Trim().Length > 0)

                                        Int32.Parse(File.ReadAllText(path).Trim()))

                                if natural then
                                    File.WriteAllText(Path.Combine(directory, "release"), "")
                                else
                                    owner.stop ()

                                let code =
                                    owner.completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

                                Expect.equal
                                    code
                                    (if natural then 17 else 137)
                                    "root exit status survives repeated adoption"

                                expectReaped pids
                            finally
                                owner.close ())
                testCase "MCP stdio cleanup owns escaped descendants after server exit or disposal"
                <| fun () ->
                    for natural in [ false; true ] do
                        fixture (fun directory ->
                            let script = Path.Combine(directory, "server.sh")
                            File.WriteAllText(script, "cd '" + directory + "'; printf 'ready\n'; " + escape)
                            let transport = McpStdioTransport.stdioTransport 1024 "/bin/sh" [ script ]

                            try
                                Expect.equal
                                    (transport.receive().WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult())
                                    (Some "ready")
                                    "MCP receives unmodified server stdout"

                                let pids = descendants directory

                                if natural then
                                    File.WriteAllText(Path.Combine(directory, "release"), "")

                                    Expect.isNone
                                        (transport
                                            .receive()
                                            .WaitAsync(TimeSpan.FromSeconds 5.)
                                            .GetAwaiter()
                                            .GetResult())
                                        "EOF follows owned cleanup"

                                transport.dispose ()
                                expectReaped pids
                            finally
                                transport.dispose ())
                testCase "loss of the process owner reports unknown cleanup"
                <| fun () ->
                    fixture (fun directory ->
                        let owner = launch directory "echo $$; IFS= read -r ignored"

                        try
                            let pid =
                                owner.child.StandardOutput
                                    .ReadLineAsync()
                                    .WaitAsync(TimeSpan.FromSeconds 5.)
                                    .GetAwaiter()
                                    .GetResult()
                                |> Option.ofObj
                                |> Option.get
                                |> Int32.Parse

                            use command = Process.GetProcessById pid
                            owner.child.Kill()
                            Expect.isTrue (owner.child.WaitForExit 5000) "the helper was forcibly killed"

                            Expect.throws
                                (fun () ->
                                    owner.completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                                    |> ignore)
                                "a missing cleanup report cannot become success"

                            Expect.throws (fun () -> owner.close ()) "the closer preserves unknown cleanup"

                            Expect.isTrue
                                (command.WaitForExit 5000)
                                "closing the fixture stdin lets its orphaned reader exit"
                        finally
                            try
                                owner.close ()
                            with _ ->
                                ())
                testCase "closing before startup and failed startup leave no process owner"
                <| fun () ->
                    fixture (fun directory ->
                        let owner = launch directory "exec sleep 30"
                        let pid = owner.child.Id
                        owner.close ()
                        owner.close ()
                        Expect.isFalse (Directory.Exists(sprintf "/proc/%d" pid)) "early closure joins the helper"

                        let info =
                            ProcessStartInfo(Path.Combine(directory, "missing"), UseShellExecute = false)

                        let failed = OwnedProcess.start info
                        let pid = failed.child.Id

                        Expect.throws
                            (fun () ->
                                failed.completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                                |> ignore)
                            "startup failure stays a failure"

                        Expect.throws (fun () -> failed.close ()) "cleanup reports the retained startup failure"
                        Expect.isFalse (Directory.Exists(sprintf "/proc/%d" pid)) "failed startup leaves no helper") ] ]
