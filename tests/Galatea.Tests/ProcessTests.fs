module Galatea.Tests.ProcessTests

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Engine
open Galatea.TestSupport
open Galatea.Tests.EngineFixture

let private ct = CancellationToken.None

let private env =
    Map.ofList
        [
            "PATH", "/usr/bin:/bin"
            "LANG", "C"
            "OPENAI_API_KEY", "secret"
            "LD_PRELOAD", "fake.so"
            "GALATEA_SERVER_TOKEN", "secret"
            "LC_KEY", "secret"
            "BASH_ENV", "untrusted"
        ]

let private request (dir: TempDir) cmd =
    {
        cmd = cmd
        cwd = dir.Root
        waitMs = 5000
        pty = false
        background = false
        stallTimeoutMs = None
        env = env
        logDir = dir.Path "files"
    }

let private direct (dir: TempDir) command args =
    {
        command = command
        args = args
        cwd = dir.Root
        env = env
        stdin = [||]
        timeoutMs = 5000
        maxOutputBytes = 65536
    }

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

[<DllImport("libc", SetLastError = true)>]
extern int private waitpid(int pid, int& status, int options)

[<DllImport("libc")>]
extern int private dup(int fd)

let private gone pid =
    kill (pid, 0) < 0 && Marshal.GetLastPInvokeError() = 3

let private assertReaped pid =
    let mutable status = 0
    let code = waitpid (pid, &status, 1)
    let error = Marshal.GetLastPInvokeError()
    Expect.equal (code, error) (-1, 10) "no child left to wait for (ECHILD)"
    Expect.isTrue (gone pid) "process disappeared"

let private waitFor (table: ProcessTable) id marker =
    waitUntil
        (TimeSpan.FromSeconds 4.)
        (fun _ ->
            Task.FromResult(
                table.TryGetContext id
                |> Option.exists (fun c -> c.recentOutput.Contains(marker: string))
            ))
        marker

let tests =
    testList
        "integration.process"
        [
            test "detached spawn rejects NUL in every native string" {
                for exe, args, vars, cwd in
                    [
                        "/bin/sh\000extra", [], [], "/"
                        "/bin/sh", [ "arg\000extra" ], [], "/"
                        "/bin/sh", [], [ "NA\000ME=value" ], "/"
                        "/bin/sh", [], [ "NAME=value\000extra" ], "/"
                        "/bin/sh", [], [], "/\000extra"
                    ] do
                    Expect.throwsT<ArgumentException>
                        (fun () ->
                            let pid = Process.spawnDetached exe ("-c" :: ":" :: args) vars cwd
                            Process.waitDetached pid true |> ignore)
                        "reject before spawning"
            }

            testCaseTask "process notifications recover after a callback throws"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let mutable attempts = 0

                    let changed _ =
                        if Interlocked.Increment(&attempts) = 1 then
                            invalidOp "first publication failed"

                    use table = new ProcessTable(onChanged = changed)

                    let req =
                        { request dir "read line" with
                            background = true
                        }

                    do!
                        throwsTask<InvalidOperationException>
                            (fun () -> task { let! _ = table.Exec(req, ct) in return () })
                            "first failure propagates"

                    let! next = table.Exec(req, ct)
                    Expect.isOk next "next process starts"
                    Expect.equal (Volatile.Read &attempts) 2 "next launch reaches the callback"
                }

            testCaseTask "default table admits more than 64 active shells and retains only 256 exits"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let events = Collections.Concurrent.ConcurrentQueue<ProcessChange>()
                    use table = new ProcessTable(onChanged = events.Enqueue)

                    let req =
                        { request dir "read line" with
                            background = true
                        }

                    let! started = Array.init 72 (fun _ -> table.Exec(req, ct)) |> Task.WhenAll
                    let ids = started |> Array.map (fun result -> (ok result).procId)
                    Expect.equal (table.ListActive().Length) ids.Length "all waiting for stdin"

                    let! results =
                        ids
                        |> Array.map (fun id -> table.Send(id, "done\n", true, 5000, ct))
                        |> Task.WhenAll

                    for result in results do
                        Expect.equal (ok result).status (ProcessStatus.Exited 0) "clean exit"

                    let! more =
                        Array.init 200 (fun _ -> table.Exec(request dir "exit 0", ct)) |> Task.WhenAll

                    let all = Array.append ids (more |> Array.map (fun result -> (ok result).procId))

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun _ ->
                                let retained = all |> Array.filter (table.TryGetContext >> Option.isSome)
                                Task.FromResult(retained.Length = 256))
                            "finished metadata trimmed without another Exec"

                    Expect.isEmpty (table.ListActive()) "all joined"

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun _ -> Task.FromResult(events.Count >= all.Length * 2))
                            "exit callbacks"

                    let byId =
                        events.ToArray()
                        |> Array.groupBy (function
                            | ProcessChange.Started p -> p.procId
                            | ProcessChange.Stopped id -> id)

                    Expect.equal byId.Length all.Length "all launches reported"

                    for id, changes in byId do
                        match changes with
                        | [| ProcessChange.Started summary; ProcessChange.Stopped stopped |] ->
                            Expect.equal (summary.procId, stopped) (id, id) "start precedes stop"
                        | other -> failtestf "Unexpected lifecycle for %s (%d events)" id other.Length
                }

            testCaseTask "96 simultaneous launches capture both streams and reap every PID"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    let jobs =
                        Array.init 96 (fun i ->
                            Process.runDirect
                                (direct dir "sh" [ "-c"; $"printf 'job-{i}'; echo $$ >&2; read input || exit 0" ])
                                ct)

                    let! results = (Task.WhenAll jobs).WaitAsync(TimeSpan.FromSeconds 6.)

                    for i = 0 to results.Length - 1 do
                        let result = ok results[i]
                        Expect.equal result.exitCode 0 "clean exit"
                        Expect.equal (Encoding.UTF8.GetString result.stdout) $"job-{i}" "exact capture"
                        assertReaped (int (Encoding.UTF8.GetString result.stderr))
                }
            testCaseTask "early EOF and a descendant holding both pipes do not strand the leader"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    for cmd in [ "exec >&- 2>&-; sleep 0.1"; "sleep 30 &" ] do
                        let! run =
                            (Process.runDirect (direct dir "sh" [ "-c"; $"echo $$; {cmd}\nexit 7" ]) ct)
                                .WaitAsync(TimeSpan.FromSeconds 3.)

                        let result = ok run
                        Expect.equal result.exitCode 7 "leader status"
                        assertReaped (int (Encoding.UTF8.GetString result.stdout))
                }
            test "poll packs only live descriptors and preserves timer-only watches" {
                let slots = ResizeArray<int * int16>()
                let add fd events = slots.Add(fd, events)
                let reading, writing = TaskCompletionSource(), TaskCompletionSource()
                let pack = Spawn.PollReactor.tryPack add
                Expect.isTrue (pack reading.Task 5 -1 7 1s) "merged output and leader"
                Expect.isTrue (pack writing.Task 6 -1 -1 4s) "stdin"
                writing.SetResult()
                Expect.isFalse (pack writing.Task 6 -1 -1 4s) "interrupted before polling"
                Expect.isTrue (pack reading.Task -1 -1 -1 1s) "waiting for SIGCHLD or deadline"
                Expect.equal (List.ofSeq slots) [ 5, 1s; 7, 1s; 6, 4s ] "no placeholders or stale descriptors"
            }

            testCaseTask "interrupted stdin watches leave the merged output and next writer live"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let table = new ProcessTable()
                    use _table = table :> IAsyncDisposable

                    let cmd =
                        "echo ready; while [ ! -e release ]; do sleep 0.01; done; cat >/dev/null; echo drained"

                    let! started =
                        table.Exec(
                            { request dir cmd with
                                background = true
                            },
                            ct
                        )

                    let id = (ok started).procId
                    do! waitFor table id "ready"
                    let input = String('x', 1048576)

                    for _ in 1..16 do
                        use stop = new CancellationTokenSource()
                        let blocked = table.Send(id, input, false, 0, stop.Token)
                        Expect.isFalse blocked.IsCompleted "write watch alongside merged output watch"
                        stop.Cancel()

                        do!
                            throwsTask<OperationCanceledException>
                                (fun () -> task { let! _ = blocked.WaitAsync Fixtures.timeout in return () })
                                "interrupted writer"

                    let next = table.Send(id, input, true, 5000, ct)
                    dir.Write "release" "" |> ignore
                    let! reply = next.WaitAsync Fixtures.timeout
                    Expect.equal (ok reply).status (ProcessStatus.Exited 0) "new write and EOF delivered"
                    Expect.stringContains (ok reply).output "drained" "read watch still live"
                }
            testCaseTask "TERM on a silent leader arms and respects the earlier SIGKILL deadline"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let! launched =
                        table.Exec(
                            { request dir "trap '' TERM; echo $$ ready; exec sleep 30" with
                                background = true
                            },
                            ct
                        )

                    let id = (ok launched).procId
                    do! waitFor table id "ready"
                    let pid = int (table.TryGetContext(id).Value.recentOutput.Split(' ')[0])
                    let timer = Diagnostics.Stopwatch.StartNew()
                    let first = table.Kill(id, 5000)
                    let! killed = table.Kill(id, 150).WaitAsync(TimeSpan.FromSeconds 2.)
                    ok killed
                    let! joined = first
                    ok joined
                    Expect.isGreaterThanOrEqual timer.ElapsedMilliseconds 120L "grace honored"
                    let! result = table.Wait(id, 0, None, ct)
                    Expect.equal (ok result).status (ProcessStatus.Exited 137) "SIGKILL"
                    assertReaped pid
                }
            testCaseTask "pipe merges stderr, honors cwd, cleans environment and resets SIGPIPE for pipelines"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()
                    let! run = table.Exec(request dir "pwd; echo err >&2; env; yes | head -n 1", ct)
                    let r = ok run
                    Expect.equal r.status (ProcessStatus.Exited 0) "pipeline exits"
                    Expect.stringEnds r.output "y\n" "SIGPIPE is silent"

                    for text in [ dir.Root; "err"; "LANG=C"; "PATH=/usr/bin:/bin" ] do
                        Expect.stringContains r.output text "retained"

                    for text in
                        [
                            "OPENAI_API_KEY"
                            "GALATEA_SERVER_TOKEN"
                            "LD_PRELOAD"
                            "LC_KEY"
                            "BASH_ENV"
                            "Broken pipe"
                        ] do
                        Expect.isFalse (r.output.Contains text) text

                    Expect.equal (File.ReadAllText r.logPath) r.output "log mirrors pipe"
                    Expect.equal (mode r.logPath) 0o600 "log is private"
                    let! again = table.Wait(r.procId, 500, None, ct)
                    Expect.equal (ok again).output "" "wait consumes only new output"
                }
            testCaseTask "exec failure and chdir failure return synchronous errno, not exit 127"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let missing = dir.Path "absent"

                    for req in
                        [
                            direct dir missing []
                            { direct dir "/bin/sh" [] with
                                cwd = missing
                            }
                        ] do
                        let! result = Process.runDirect req ct

                        match result with
                        | Ok _ -> failtest "unexpected successful spawn"
                        | Error text -> Expect.stringContains text "errno 2" "ENOENT from child"

                    let! run = Process.runDirect (direct dir "sh" [ "-c"; "exit 127" ]) ct
                    Expect.equal (ok run).exitCode 127 "real exit"
                    let! nul = Process.runDirect (direct dir "echo" [ "before\000after" ]) ct
                    Expect.isError nul "no NUL truncation"
                }
            testCaseTask "direct search uses the child PATH and skips files this user cannot execute"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let fake = dir.Write "sh" "#!/bin/sh\necho hijacked"
                    // The other-execute bit alone does not grant execute access to the owner.
                    File.SetUnixFileMode(
                        fake,
                        enum (
                            if Galatea.UnixFileStatus.geteuid () = 0u then
                                0o600
                            else
                                0o601
                        )
                    )

                    let defaults = "/usr/bin:/bin"
                    let mixed = dir.Root + ":" + defaults

                    for path, expected in [ "", defaults; ".:./bin", defaults; mixed, mixed ] do
                        let req =
                            { direct dir "sh" [ "-c"; "printf '%s' \"$PATH\"" ] with
                                env = env.Add("PATH", path)
                            }

                        let! run = Process.runDirect req ct
                        Expect.equal (ok run).stdout (bytes expected) "resolved system shell and matching PATH"
                }
            testCaseTask "exec closes even deliberately inheritable descriptors"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use file = File.OpenRead(dir.Write "private" "never inherited")
                    let fd = dup (int (file.SafeFileHandle.DangerousGetHandle()))
                    Expect.isGreaterThan fd 3 "dup deliberately clears CLOEXEC"
                    use _duplicate = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true)

                    let! run =
                        Process.runDirect (direct dir "sh" [ "-c"; $"test ! /dev/fd/{fd} -ef private" ]) ct

                    Expect.equal (ok run).exitCode 0 "child cannot see the file"
                }
            testCaseTask "a failed process start returns its slot before the next admission"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use table = new ProcessTable(maxConcurrent = 1)
                    let req = request tmp "exit 0"
                    let! failed = table.Exec({ req with cwd = tmp.Path "missing" }, ct)
                    Expect.isError failed "child did not start"
                    let! next = table.Exec(req, ct)
                    Expect.equal (ok next).status (ProcessStatus.Exited 0) "slot available"
                }

            testCaseTask "foreground cancellation joins the launched child before releasing its slot"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable(maxConcurrent = 1)
                    use cancel = new CancellationTokenSource()
                    let work = table.Exec(request dir "echo $$ ready; exec sleep 30", cancel.Token)
                    let id = (List.exactlyOne (table.ListActive())).procId
                    do! waitFor table id "ready"
                    let pid = int (table.TryGetContext(id).Value.recentOutput.Split(' ')[0])
                    cancel.Cancel()

                    do!
                        throwsTask<OperationCanceledException>
                            (fun () -> task { let! _ = work.WaitAsync(TimeSpan.FromSeconds 3.) in return () })
                            "propagated cancellation"

                    assertReaped pid
                    let! next = table.Exec(request dir "echo done", ct)
                    Expect.equal (ok next).output "done\n" "slot available"
                }
            testCaseTask "wait batches output until exit instead of returning on first readable chunk"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let req =
                        { request dir "read line; echo first; sleep 0.15; echo second" with
                            background = true
                        }

                    let! start = table.Exec(req, ct)
                    let id = (ok start).procId
                    let! sent = table.Send(id, "go\n", false, 0, ct)
                    let! waited = table.Wait(id, 3000, None, ct)
                    Expect.equal (ok waited).status (ProcessStatus.Exited 0) "exit"
                    Expect.equal ((ok sent).output + (ok waited).output) "first\nsecond\n" "both chunks"
                }
            testCaseTask "direct argv is literal, input is binary and stdout/stderr share the cap"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    let! literal =
                        Process.runDirect (direct dir "printf" [ "%s"; "$(echo injected) ; *" ]) ct

                    Expect.equal (ok literal).stdout (bytes "$(echo injected) ; *") "argv preserved"
                    let data = Array.init 200000 byte

                    let! binary =
                        Process.runDirect
                            { direct dir "cat" [] with
                                stdin = data
                                maxOutputBytes = data.Length
                            }
                            ct

                    Expect.sequenceEqual (ok binary).stdout data "stream input while draining output"

                    let! run =
                        Process.runDirect
                            { direct dir "sh" [ "-c"; "printf out; printf error >&2" ] with
                                maxOutputBytes = 6
                            }
                            ct

                    let r = ok run
                    Expect.equal (r.stdout.Length + r.stderr.Length) 6 "combined bound"
                    Expect.isTrue r.truncated "truncation signaled"
                }
            testCaseTask "a blocked stdin writer still times out and is reaped"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    let req =
                        { direct dir "sh" [ "-c"; "echo $$ > pid; trap '' TERM; exec sleep 30" ] with
                            stdin = Array.zeroCreate 1048576
                            timeoutMs = 300
                        }

                    let! result = (Process.runDirect req ct).WaitAsync(TimeSpan.FromSeconds 4.)
                    Expect.isError result "timeout"
                    assertReaped (int (File.ReadAllText(dir.Path "pid")))
                }
            testCaseTask "background waits batch output, send EOF closes a pipe, cap recovers"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable(maxConcurrent = 1)

                    let req =
                        { request dir "printf ready; exec cat" with
                            background = true
                        }

                    let! start = table.Exec(req, ct)
                    let id = (ok start).procId
                    Expect.equal (ok start).status ProcessStatus.Running "background"
                    Expect.equal (List.exactlyOne (table.ListActive())).procId id "active process"
                    let! refused = table.Exec(req, ct)
                    Expect.isError refused "concurrency cap"
                    do! waitFor table id "ready"
                    let! stalled = table.Wait(id, 2000, Some 40, ct)
                    Expect.equal (ok stalled).status ProcessStatus.Stalled "quiet window"
                    let! sent = table.Send(id, "pipe-data", true, 3000, ct)
                    Expect.equal (ok sent).status (ProcessStatus.Exited 0) "EOF"
                    Expect.stringContains (ok sent).output "pipe-data" "data returned"
                    let! next = table.Exec(request dir "exit 4", ct)
                    Expect.equal (ok next).status (ProcessStatus.Exited 4) "slot released"
                    let! late = table.Send((ok next).procId, "", true, 0, ct)
                    Expect.isError late "cannot send EOF after exit"
                    Expect.isEmpty (table.ListActive()) "no running children"
                }
            testCaseTask "a quiet wait stalls at its deadline and a second EOF fails while still running"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let! start =
                        table.Exec(
                            { request dir "cat >/dev/null; exec sleep 30" with
                                waitMs = 50
                                stallTimeoutMs = Some 50
                            },
                            ct
                        )

                    let r = ok start
                    Expect.equal r.status ProcessStatus.Stalled "equal deadlines"
                    let! first = table.Send(r.procId, "", true, 0, ct)
                    Expect.equal (ok first).status ProcessStatus.Running "first EOF accepted"
                    let! second = table.Send(r.procId, "", true, 0, ct)
                    Expect.isError second "stdin already closed"
                }
            testCaseTask "kill promptly reaps a TERM handler and its grandchild before the grace deadline"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let script =
                        """trap 'wait "$child"; exit 0' TERM; sleep 30 & child=$!; echo "$$ $child ready"; wait"""

                    let! start =
                        table.Exec(
                            { request dir script with
                                background = true
                            },
                            ct
                        )

                    let id = (ok start).procId
                    do! waitFor table id "ready"
                    let ids = table.TryGetContext(id).Value.recentOutput.Split ' '
                    let waiting = table.Wait(id, 3000, None, ct)
                    let! stopped = table.Kill(id, 3000).WaitAsync(TimeSpan.FromMilliseconds 750.)
                    ok stopped
                    let! result = waiting
                    Expect.equal (ok result).status (ProcessStatus.Exited 0) "leader trap waited for child"
                    assertReaped (int ids[0])
                    Expect.isTrue (gone (int ids[1])) "grandchild also gone"
                    let! again = table.Kill(id, 0)
                    ok again
                }
            testCaseTask "disposing an active table escalates TERM, joins every child and closes admission"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let! runs =
                        Task.WhenAll
                            [|
                                for _ in 1..4 ->
                                    table.Exec(
                                        { request dir "trap '' TERM; echo $$ ready; exec sleep 30" with
                                            background = true
                                        },
                                        ct
                                    )
                            |]

                    let ids = runs |> Array.map (fun r -> (ok r).procId)

                    for id in ids do
                        do! waitFor table id "ready"

                    let pids =
                        ids
                        |> Array.map (fun id -> int (table.TryGetContext(id).Value.recentOutput.Split(' ')[0]))

                    do! table.DisposeAsync()
                    Array.iter assertReaped pids
                    Expect.isEmpty (table.ListActive()) "empty after dispose"
                    let! closed = table.Exec(request dir "true", ct)
                    Expect.isError closed "closed"
                }
            testCaseTask "PTY Ctrl-C interrupts foreground cat and leaves interactive shell in control"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let req =
                        { request dir "exec /bin/sh -i" with
                            pty = true
                            background = true
                        }

                    let! start = table.Exec(req, ct)
                    let id = (ok start).procId

                    let! cat =
                        table.Send(id, "stty -echo; printf 'cat-%s\\n' started; cat\n", false, 500, ct)

                    Expect.equal (ok cat).status ProcessStatus.Running "interactive"
                    do! waitFor table id "cat-started"
                    let! line = table.Send(id, "interactive-input\n", false, 500, ct)
                    Expect.stringContains (ok line).output "interactive-input" "cat sees input"
                    let! ctrl = table.Send(id, "\003", false, 500, ct)
                    Expect.equal (ok ctrl).status ProcessStatus.Running "shell survived Ctrl-C"
                    let context = table.TryGetContext(id).Value
                    Expect.equal context.launchCommand req.cmd "review launch command"
                    Expect.equal context.cwd req.cwd "review launch directory"
                    Expect.stringContains context.recentOutput "cat-started" "review output"
                    Expect.stringContains context.recentStdin "\003" "review raw stdin"
                    let! finish = table.Send(id, "printf 'shell-%s\\n' alive; exit 7\n", false, 2000, ct)
                    Expect.stringContains (ok finish).output "shell-alive" "shell regained foreground"
                    Expect.equal (ok finish).status (ProcessStatus.Exited 7) "exit status"
                }
            testCaseTask "stdin and output retain independent review tails"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let! start =
                        table.Exec(
                            { request dir "wc -c" with
                                background = true
                            },
                            ct
                        )

                    let id = (ok start).procId
                    let! sent = table.Send(id, String('a', 5000), true, 5000, ct)
                    Expect.equal (ok sent).status (ProcessStatus.Exited 0) "read all stdin"
                    let context = table.TryGetContext(id).Value
                    Expect.equal context.recentStdin (String('a', 4096)) "bounded stdin"
                    Expect.equal (context.recentOutput.Trim()) "5000" "only process output"
                }
            testCaseTask "flood drains well past disk and memory caps"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable(maxLogBytes = 65536)
                    let! run = table.Exec(request dir "head -c 4194304 /dev/zero; printf drained", ct)
                    let r = ok run
                    Expect.equal r.status (ProcessStatus.Exited 0) "no pipe deadlock"
                    Expect.equal (FileInfo r.logPath).Length 65536L "hard log cap"
                    Expect.isTrue r.truncated "ring truncated"
                    Expect.stringEnds r.output "drained" "tail preserved"
                    let recent = table.TryGetContext(r.procId).Value.recentOutput
                    Expect.equal (Encoding.UTF8.GetByteCount recent) 4096 "review cap"
                    Expect.stringEnds recent "drained" "review tail"
                }
            testCaseTask "failed launches emit no lifecycle events and fast exits preserve start before stop"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let changes = System.Collections.Concurrent.ConcurrentQueue<ProcessChange>()
                    use table = new ProcessTable(onChanged = changes.Enqueue)

                    let! missing =
                        table.Exec(
                            { request dir "true" with
                                cwd = Path.Combine(dir.Root, "missing")
                            },
                            ct
                        )

                    Expect.isError missing "missing cwd fails"
                    Expect.isEmpty (table.ListActive()) "failed launch not active"
                    Expect.isEmpty (changes.ToArray()) "no phantom events"

                    let! ran = table.Exec(request dir "true", ct)
                    let id = (ok ran).procId

                    let! _ =
                        task {
                            let mutable i = 0

                            while i < 50 && changes.Count < 2 do
                                do! Task.Delay(10, ct)
                                i <- i + 1
                        }

                    match List.ofArray (changes.ToArray()) with
                    | [ ProcessChange.Started s; ProcessChange.Stopped stoppedId ] ->
                        Expect.equal s.procId id "started id"
                        Expect.equal stoppedId id "stopped id"
                    | other -> failtest $"expected started then stopped, got {other}"
                }
        ]
