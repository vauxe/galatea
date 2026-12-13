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
        notifyAfterMs = None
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

[<DllImport("libc")>]
extern uint32 private geteuid()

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
                    File.SetUnixFileMode(fake, enum (if geteuid () = 0u then 0o600 else 0o601))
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
                            notifyAfterMs = Some 200
                        }

                    let! start = table.Exec(req, ct)
                    let id = (ok start).procId
                    Expect.equal (ok start).status ProcessStatus.Running "background"
                    Expect.isSome (List.exactlyOne (table.ListActive())).notifyAt "notify deadline"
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
        ]
