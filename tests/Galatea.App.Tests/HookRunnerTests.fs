module Galatea.App.HookRunnerTests

open Galatea.Core
open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.App.Tools

let private session = SessionId "session"

let private toolName = "edit"
let private arguments = """{"path":"file.txt"}"""

let private write command timeout =
    {
        matcher = None
        command = command
        timeoutMs = timeout
    }

let private integration name test =
    testCaseTask name (fun () ->
        task {
            if not (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) then
                skiptest "POSIX hook execution"

            return! Fixtures.withDirectory "galatea-hook-" test
        })

let tests =
    testList
        "hook runner"
        [
            testList
                "unit"
                [
                    testCase "hook matchers support absent, exact, union, and wildcard patterns"
                    <| fun () ->
                        Expect.isTrue (HookMatcher.matches None "read") "absent matches all"
                        Expect.isTrue (HookMatcher.matches (Some "shell") "shell") "exact match"
                        Expect.isFalse (HookMatcher.matches (Some "shell") "shell_other") "anchored match"
                        Expect.isTrue (HookMatcher.matches (Some " edit | write ") "write") "trimmed union"
                        Expect.isTrue (HookMatcher.matches (Some "mcp_*") "mcp_search") "glob"
                        Expect.isFalse (HookMatcher.matches (Some "mcp_*") "Mcp_search") "case sensitive"

                    testCase "payload contains event-specific fields and preserves structured input"
                    <| fun () ->
                        let inspect event name action =
                            use document = JsonDocument.Parse(HookRunner.payload event)
                            let root = document.RootElement
                            let value (key: string) = root.GetProperty(key).GetString()
                            Expect.equal (value "event") name "event key"
                            Expect.equal (value "session_id") "session" "session key"
                            Expect.equal (value "workdir") "/work" "directory"
                            action root

                        inspect
                            (HookEvent.PreToolUse(session, Some "/work", toolName, arguments))
                            "pre_tool_use"
                            (fun root ->
                                Expect.equal (root.GetProperty("tool_name").GetString()) "edit" "tool name"

                                Expect.equal
                                    (root.GetProperty("tool_input").GetProperty("path").GetString())
                                    "file.txt"
                                    "JSON input carries its type")

                        inspect
                            (HookEvent.PostToolUse(session, Some "/work", toolName, arguments, Outcome.Failed "error"))
                            "post_tool_use"
                            (fun root ->
                                let outcome = root.GetProperty("outcome")
                                Expect.equal (outcome.GetProperty("kind").GetString()) "failed" "outcome kind"
                                Expect.equal (outcome.GetProperty("text").GetString()) "error" "failure text")

                        inspect (HookEvent.Stop(session, Some "/work", "done")) "stop" (fun root ->
                            Expect.equal (root.GetProperty("assistant_text").GetString()) "done" "assistant text")

                    testCase "hook exit status determines whether feedback blocks"
                    <| fun () ->
                        Expect.equal
                            (HookRunner.decide 0 " feedback \n")
                            (HookOutcome.Continue(Some "feedback"))
                            "success uses trimmed output"

                        Expect.equal (HookRunner.decide 0 " ") (HookOutcome.Continue None) "blank success"
                        Expect.equal (HookRunner.decide 2 " reason ") (HookOutcome.Block "reason") "block reason"
                        Expect.equal (HookRunner.decide 2 "") (HookOutcome.Block "Blocked by hook.") "default reason"

                        Expect.equal
                            (HookRunner.decide 3 "error")
                            (HookOutcome.Continue None)
                            "other exits are nonblocking"

                    testCase "a pre-cancelled hook chain returns caller cancellation"
                    <| fun () ->
                        use cancellation = new CancellationTokenSource()
                        cancellation.Cancel()

                        let runner =
                            HookRunner.create
                                { HooksConfiguration.empty with
                                    stop = [ write "exit 0" 5_000 ]
                                }

                        let running =
                            runner (HookEvent.Stop(session, Some "/unused", "answer")) cancellation.Token

                        Expect.isTrue running.IsCanceled "caller cancellation is preserved"
                ]
            testList
                "integration"
                [
                    integration "Linux pre-hook blocks when both trusted setsid paths are missing" (fun directory ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux process groups"

                            let tried = ResizeArray<string>()

                            let runner =
                                HookRunner.createWithLauncher
                                    (fun path ->
                                        tried.Add path
                                        false)
                                    (fun ms (deadline: CancellationTokenSource) -> deadline.CancelAfter(int ms))
                                    { HooksConfiguration.empty with
                                        preToolUse = [ write "exit 2" 5000 ]
                                    }

                            let! outcome =
                                runner
                                    (HookEvent.PreToolUse(session, Some directory, toolName, arguments))
                                    CancellationToken.None

                            match outcome with
                            | HookOutcome.Block reason -> Expect.stringContains reason "setsid" "operator diagnostic"
                            | other -> failtestf "blocking hook was bypassed: %O" other

                            Expect.sequenceEqual tried [ "/usr/bin/setsid"; "/bin/setsid" ] "trusted candidates"
                        })

                    integration "32 completed hooks release their output pipe descriptors" (fun directory ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux procfs pipe identities"

                            let runner =
                                HookRunner.create
                                    { HooksConfiguration.empty with
                                        stop = [ write "readlink /proc/self/fd/1; printf drained >&2" 5000 ]
                                    }

                            let owned = ResizeArray<string>()

                            for _ in 1..32 do
                                let! result =
                                    runner (HookEvent.Stop(session, Some directory, "")) CancellationToken.None

                                match result with
                                | HookOutcome.Continue(Some text) ->
                                    match text.Split '\n' with
                                    | [| pipe; "drained" |] ->
                                        Expect.stringStarts pipe "pipe:[" "kernel pipe identity"
                                        owned.Add pipe
                                    | _ -> failtestf "incomplete hook output: %s" text
                                | other -> failtestf "expected captured pipe identity, got %O" other

                            let live =
                                Directory.GetFiles "/proc/self/fd"
                                |> Array.choose (fun fd -> FileInfo(fd).LinkTarget |> Option.ofObj)
                                |> Set.ofArray

                            Expect.isEmpty (Set.intersect live (Set.ofSeq owned)) "none of the 32 pipes remain open"
                        })

                    integration "command disposal closes both captured streams after draining" (fun directory ->
                        task {
                            use child =
                                Galatea.App.Common.CommandProcess.Start("printf out; printf err >&2", directory)

                            let stdout, stderr = child.StandardOutput, child.StandardError
                            use outText = new StreamReader(stdout)
                            use errText = new StreamReader(stderr)
                            let! code = child.WaitForExitAsync CancellationToken.None
                            Expect.equal code 0 "normal exit"
                            Expect.equal (outText.ReadToEnd()) "out" "stdout drains after exit"
                            Expect.equal (errText.ReadToEnd()) "err" "stderr drains after exit"
                            child.Dispose()

                            Expect.throwsT<ObjectDisposedException>
                                (fun () -> stdout.ReadByte() |> ignore)
                                "stdout closed without GC"

                            Expect.throwsT<ObjectDisposedException>
                                (fun () -> stderr.ReadByte() |> ignore)
                                "stderr closed without GC"
                        })

                    integration
                        "POSIX hooks receive JSON up to EOF and combine successful feedback in config order"
                        (fun directory ->
                            task {
                                let scripts =
                                    [
                                        { write "exit 2" 5_000 with
                                            matcher = Some "ignored"
                                        }
                                        write "cat" 5_000
                                        write "printf working > hook-workdir; printf feedback" 5_000
                                    ]

                                let runner =
                                    HookRunner.create
                                        { HooksConfiguration.empty with
                                            preToolUse = scripts
                                        }

                                let event = HookEvent.PreToolUse(session, Some directory, toolName, arguments)
                                let! result = runner event CancellationToken.None

                                Expect.equal
                                    result
                                    (HookOutcome.Continue(Some(HookRunner.payload event + "\nfeedback")))
                                    "stdin closes and output is ordered"

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(directory, "hook-workdir")))
                                    "working"
                                    "the command runs in the Session working directory"
                            })
                    integration "hook output truncation never splits a UTF-8 scalar" (fun directory ->
                        task {
                            for scalar in [ "é"; "中"; "😀" ] do
                                for retained in 1 .. System.Text.Encoding.UTF8.GetByteCount scalar - 1 do
                                    let prefix = String('a', 65_536 - retained)
                                    let file = Path.Combine(directory, "output")
                                    File.WriteAllText(file, prefix + scalar + "tail")

                                    let runner =
                                        HookRunner.create
                                            { HooksConfiguration.empty with
                                                stop = [ write "cat output" 5_000 ]
                                            }

                                    let! result =
                                        runner
                                            (HookEvent.Stop(session, Some directory, "answer"))
                                            CancellationToken.None

                                    Expect.equal
                                        result
                                        (HookOutcome.Continue(Some prefix))
                                        "only complete UTF-8 is retained"
                        })
                    integration
                        "the adapter decorator blocks execution and attaches post-tool feedback"
                        (fun directory ->
                            task {
                                let mutable executions = 0

                                let context: ToolContext =
                                    {
                                        isChild = false
                                        session = session
                                        turn = MessageId "turn"
                                        settings =
                                            {
                                                providerProfile = None
                                                instructions = None
                                                model = ""
                                                effort = None
                                                workspace =
                                                    Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                                extraDirs = []
                                                profile = None
                                                rawPrompt = false
                                                tools = Set.empty
                                                mode = PermissionMode.Default
                                                escalation = EscalationPolicy.Auto
                                            }
                                        directory = Some directory
                                        sessionDirectory = directory
                                        worktreeReads = fun _ -> Task.FromResult(Ok(None, []))
                                        reviewedPath = None
                                        reviewedRevision = None
                                        offeredTools = fun () -> []
                                        commitObservation = fun commit -> commit ()
                                        yieldTurn = ignore
                                        write = ignore
                                        save = fun _ _ -> failtest "the fixture does not save files"
                                    }

                                let adapter: ToolAdapter =
                                    {
                                        spec =
                                            {
                                                name = toolName
                                                description = ""
                                                schema = "{}"
                                            }
                                        source = ToolSource.Local "fixture"
                                        effect = ToolEffect.IsolatedWrite
                                        requiresWorkspace = true
                                        inlineWait = fun _ -> ToolInlineWait.Background
                                        target = fun _ _ -> Ok Target.Nothing
                                        run =
                                            fun _ _ _ ->
                                                executions <- executions + 1

                                                Task.FromResult(
                                                    ToolResult.ofOutcome (Outcome.Returned [ Part.Text "edited" ])
                                                )
                                    }

                                let config =
                                    { HooksConfiguration.empty with
                                        preToolUse = [ write "printf blocked; exit 2" 5_000 ]
                                        postToolUse = [ write "printf verified" 5_000 ]
                                    }

                                let! blocked =
                                    HookRunner.runTool config adapter context arguments CancellationToken.None

                                Expect.equal blocked.outcome (Outcome.Denied "blocked") "pre-tool denial"
                                Expect.equal executions 0 "the underlying tool did not run"

                                let! finished =
                                    HookRunner.runTool
                                        { config with preToolUse = [] }
                                        adapter
                                        context
                                        arguments
                                        CancellationToken.None

                                Expect.equal
                                    finished.outcome
                                    (Outcome.Returned [ Part.Text "edited"; Part.Text "\n[Hook feedback]\nverified" ])
                                    "post-tool feedback"

                                Expect.equal executions 1 "the underlying tool ran once"
                            })
                    integration "exit two blocks remaining hooks and other errors continue" (fun directory ->
                        task {
                            let scripts =
                                [
                                    write "exit 3" 5_000
                                    write "printf 'blocked'; exit 2" 5_000
                                    write "touch ran-after-block" 5_000
                                ]

                            let runner =
                                HookRunner.create
                                    { HooksConfiguration.empty with
                                        stop = scripts
                                    }

                            let! result =
                                runner (HookEvent.Stop(session, Some directory, "answer")) CancellationToken.None

                            Expect.equal result (HookOutcome.Block "blocked") "exit 2 blocks"

                            Expect.isFalse
                                (File.Exists(Path.Combine(directory, "ran-after-block")))
                                "remaining hook never starts"
                        })
                    integration
                        "Linux hook leader exit reaps a pipe-holding child before its deadline"
                        (fun directory ->
                            task {
                                if OperatingSystem.IsLinux() then
                                    let runner =
                                        HookRunner.create
                                            { HooksConfiguration.empty with
                                                stop =
                                                    [
                                                        write
                                                            "sleep 30 & echo $! > pid; printf feedback >&2; exit 2"
                                                            10000
                                                    ]
                                            }

                                    let! result =
                                        (runner
                                            (HookEvent.Stop(session, Some directory, "answer"))
                                            CancellationToken.None)
                                            .WaitAsync(TimeSpan.FromSeconds 4.)

                                    Expect.equal
                                        result
                                        (HookOutcome.Block "feedback")
                                        "merged stderr and exit code survive leader exit"

                                    let pid = File.ReadAllText(Path.Combine(directory, "pid")).Trim()

                                    do!
                                        Fixtures.eventually 3. "descendant terminated" (fun () ->
                                            let stat = Path.Combine("/proc", pid, "stat")

                                            try
                                                (File.ReadAllText stat).Contains(") Z ", StringComparison.Ordinal)
                                            with
                                            | :? FileNotFoundException
                                            | :? DirectoryNotFoundException -> true)
                            })

                    integration "timeout stops the owned process tree and later hooks still run" (fun directory ->
                        task {
                            let marker = Path.Combine(directory, "descendant")

                            let scripts =
                                [
                                    write
                                        "sleep 60 & printf '%s' \"$!\" > descendant.tmp; mv descendant.tmp descendant; wait"
                                        150
                                    write "printf 'after timeout'" 5_000
                                ]

                            let first =
                                TaskCompletionSource<unit -> unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let armTimeout (ms: int) (source: CancellationTokenSource) =
                                if ms = 150 then
                                    first.SetResult(fun () -> source.CancelAfter ms)
                                else
                                    source.CancelAfter ms

                            use watchdog = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                            let running =
                                HookRunner.createWithTimeout
                                    armTimeout
                                    { HooksConfiguration.empty with
                                        stop = scripts
                                    }
                                    (HookEvent.Stop(session, Some directory, "answer"))
                                    watchdog.Token

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! startTimeout = first.Task.WaitAsync watchdog.Token

                                            do!
                                                Fixtures.eventually 10. "descendant publishes its PID" (fun () ->
                                                    File.Exists marker)

                                            let pid = Int32.Parse(File.ReadAllText marker)
                                            startTimeout ()
                                            let! result = running

                                            Expect.equal
                                                result
                                                (HookOutcome.Continue(Some "after timeout"))
                                                "timeout is nonblocking"

                                            do!
                                                Fixtures.eventually 5. "descendant was stopped" (fun () ->
                                                    try
                                                        use child = Process.GetProcessById pid
                                                        child.HasExited
                                                    with :? ArgumentException ->
                                                        true)
                                        })
                                    (fun () ->
                                        task {
                                            watchdog.Cancel()

                                            try
                                                let! _ = running
                                                return ()
                                            with :? OperationCanceledException when watchdog.IsCancellationRequested ->
                                                return ()
                                        })
                        })
                    integration
                        "caller cancellation interrupts the running hook and stops the hook chain"
                        (fun directory ->
                            task {
                                use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                let runner =
                                    HookRunner.create
                                        { HooksConfiguration.empty with
                                            stop =
                                                [
                                                    write "touch started; sleep 30" 10_000
                                                    write "touch ran-later" 5_000
                                                ]
                                        }

                                let running =
                                    runner (HookEvent.Stop(session, Some directory, "answer")) cancellation.Token

                                while not (File.Exists(Path.Combine(directory, "started"))) do
                                    do! Task.Delay(10, cancellation.Token)

                                cancellation.Cancel()

                                try
                                    let! _ = running
                                    failtest "caller cancellation was lost"
                                with :? OperationCanceledException ->
                                    Expect.isFalse
                                        (File.Exists(Path.Combine(directory, "ran-later")))
                                        "no later hook runs"
                            })
                    integration "POSIX hook capture keeps at most 64 KiB and drains the pipe" (fun directory ->
                        task {
                            let runner =
                                HookRunner.create
                                    { HooksConfiguration.empty with
                                        stop =
                                            [
                                                write
                                                    "dd if=/dev/zero bs=1024 count=128 2>/dev/null | tr '\\000' x"
                                                    5_000
                                            ]
                                    }

                            let! result =
                                runner (HookEvent.Stop(session, Some directory, "answer")) CancellationToken.None

                            Expect.equal
                                result
                                (HookOutcome.Continue(Some(String('x', 65_536))))
                                "overlong output retains a bounded prefix"
                        })
                ]
        ]
