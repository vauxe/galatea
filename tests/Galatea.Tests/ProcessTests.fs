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

let private sandboxScope (dir: TempDir) =
    {
        workspace = dir.Dir "repo"
        addDirs = [ dir.Dir "write", false; dir.Dir "readonly", true ]
        home = dir.Dir "galatea"
        shared = dir.Dir "galatea/shared/one"
        writable = dir.Dir "galatea/shared/one/agent"
    }

let private confined name run =
    testCaseTask ("sandbox " + name)
    <| fun () ->
        task {
            match! Process.sandboxProbe.Value with
            | SandboxAvailability.Unavailable reason -> skiptest reason
            | SandboxAvailability.Available ->
                use dir = new TempDir()
                let scope = sandboxScope dir
                use table = new ProcessTable()

                let launch policy pty background cmd =
                    let scope =
                        match policy with
                        | SandboxPolicy.ReadOnly scope
                        | SandboxPolicy.WorkspaceWritable scope -> scope

                    let req =
                        { request dir cmd with
                            cwd = scope.workspace
                            env =
                                env
                                    .Add("HOME", dir.Dir "user")
                                    .Add("GALATEA_SHARED", scope.shared)
                                    .Add("GALATEA_SHARED_DIR", scope.writable)
                            pty = pty
                            background = background
                        }

                    table.Exec(req, ct, plan = ExecutionPlan.Confined policy)

                do! run dir scope table launch
        }

let private success result =
    let r = ok result
    Expect.equal r.status (ProcessStatus.Exited 0) r.output
    r.output

let private detachedPid delay =
    let mutable pid = None

    let rec find parent =
        for thread in Directory.GetDirectories($"/proc/{parent}/task") do
            for child in
                (File.ReadAllText(Path.Combine(thread, "children"))).Split(' ', StringSplitOptions.RemoveEmptyEntries) do
                let args = File.ReadAllText($"/proc/{child}/cmdline").Split '\000'

                if Array.contains delay args then
                    pid <- Some(int child)
                elif Directory.Exists $"/proc/{child}/task" then
                    find (int child)

    find Environment.ProcessId
    pid

let private initGit (dir: TempDir) =
    let repo = dir.Dir "repo"
    let git = Galatea.GitFixture.run repo
    git [ "init"; "-q" ]
    git [ "config"; "user.name"; "Test" ]
    git [ "config"; "user.email"; "test@example.test" ]
    dir.Write "repo/sub/tracked" "base" |> ignore
    dir.Write "repo/parent-only" "private" |> ignore
    git [ "add"; "." ]
    git [ "commit"; "-m"; "initial" ]
    repo

let tests =
    testList
        "integration.process"
        [
            test "temporary fixtures resolve parent aliases and remove the canonical directory" {
                use dir = new TempDir()
                Expect.equal dir.Root (Galatea.HostPaths.resolveRealPath dir.Root |> ok) "canonical system temp"
                let parent = dir.Dir "parent"
                let alias = Directory.CreateSymbolicLink(dir.Path "alias", parent)

                let created =
                    use nested = new TempDir(alias.FullName)
                    Expect.equal (Path.GetDirectoryName nested.Root) parent "resolved aliased parent"
                    Expect.equal (nested.Path "child") (Path.Combine(nested.Root, "child")) "canonical child path"
                    nested.Root

                Expect.isFalse (Directory.Exists created) "disposed temporary fixture"
            }
            testSequenced
            <| (testCaseTask "sandbox shellPassEnv forwards only selected non-credentials to both plans"
                <| fun () ->
                    task {
                        use dir = new TempDir()
                        let scope = sandboxScope dir

                        let config =
                            Config.parseConfig
                                """{"shellPassEnv":["BUILD23_MODE","BUILD23_TOKEN","BUILD23_PROVIDER"],
                            "providers":[{"name":"test","kind":"openai","apiKeyEnv":"BUILD23_PROVIDER"}]}"""B
                            |> ok

                        use table = new ProcessTable(config = config)

                        let names =
                            config.shellPassEnv
                            |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

                        try
                            for name, _ in names do
                                Environment.SetEnvironmentVariable(name, "test")

                            let! capability = Process.sandboxProbe.Value

                            for plan in
                                [
                                    ExecutionPlan.Direct
                                    if capability.IsAvailable then
                                        ExecutionPlan.Confined(SandboxPolicy.WorkspaceWritable scope)
                                ] do
                                let req =
                                    { request dir "printf '%s' $BUILD23_MODE/$BUILD23_TOKEN/$BUILD23_PROVIDER" with
                                        cwd = scope.workspace
                                    }

                                let! result = table.Exec(req, ct, plan)
                                Expect.equal (success result) "test//" "filtered host values"
                        finally
                            for name, value in names do
                                Environment.SetEnvironmentVariable(name, value)
                    })
            confined "isolates writable roots, peers, secrets and private temp in both policies"
            <| fun dir s _ launch ->
                task {
                    let userPath, writePath, readonlyPath =
                        dir.Path "user", dir.Path "write", dir.Path "readonly"

                    let key = dir.Write "user/.ssh/id_rsa" "PRIVATE"
                    let data = dir.Write "galatea/keys/secret" "SECRET"
                    let skill = dir.Write "galatea/skills/doc" "skill"
                    let outside = dir.Write "outside" "host"
                    let peer = dir.Write "galatea/shared/one/peer/doc" "peer"

                    let check =
                        $"""set -e
test ! -r '{key}' && test ! -r '{data}' && test ! -r '{outside}' || exit 30
test "$HOME" != '{userPath}'
touch "$HOME/test" "$XDG_CACHE_HOME/test" "$TMPDIR/test"
cat '{peer}' '{skill}'
for f in '{peer}' '{skill}' '{readonlyPath}/new' "$GALATEA_SHARED/new"; do
  if touch "$f" 2>/dev/null; then exit 31; fi
done
"""

                    let! rw =
                        launch
                            (SandboxPolicy.WorkspaceWritable s)
                            false
                            false
                            (check + $"touch local '{writePath}/local' \"$GALATEA_SHARED_DIR/local\"")

                    Expect.stringContains (success rw) "peerskill" "read-only imports"

                    for path in [ "repo/local"; "write/local"; "galatea/shared/one/agent/local" ] do
                        Expect.isTrue (File.Exists(dir.Path path)) path

                    let! ro =
                        launch
                            (SandboxPolicy.ReadOnly s)
                            false
                            false
                            (check
                             + $"for f in local '{writePath}/local' \"$GALATEA_SHARED_DIR/local\"; do if touch \"$f\" 2>/dev/null; then exit 32; fi; done")

                    success ro |> ignore
                }
            confined "cannot connect to a real host listener"
            <| fun _ s _ launch ->
                task {
                    use server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
                    server.Start()
                    let port = (server.LocalEndpoint :?> System.Net.IPEndPoint).Port

                    let! result =
                        launch
                            (SandboxPolicy.WorkspaceWritable s)
                            false
                            false
                            $"""/usr/bin/python3 -c 'import socket
s=socket.socket()
s.settimeout(1)
assert s.connect_ex(("127.0.0.1",{port})) != 0'"""

                    success result |> ignore
                    Expect.isFalse (server.Pending()) "host never reached"
                }
            confined "rejects unrelated gitfiles, invalid backlinks and metadata under host temp"
            <| fun dir scope _ launch ->
                task {
                    use host = TempDir.UnderArtifacts()
                    let repo = initGit host
                    let git = Galatea.GitFixture.run repo
                    let linked = host.Path "legitimate"
                    git [ "worktree"; "add"; "--detach"; linked ]
                    let gitdir = host.Path "repo/.git/worktrees/legitimate"
                    let hostTemp = Galatea.HostPaths.resolveRealPath "/tmp" |> ok
                    use temp = new TempDir(hostTemp)
                    Expect.equal (Path.GetDirectoryName temp.Root) hostTemp "independent of TMPDIR"
                    let tempRepo = initGit temp

                    let refuse target =
                        task {
                            dir.Write "repo/.git" ("gitdir: " + target + "\n") |> ignore
                            let! result = launch (SandboxPolicy.WorkspaceWritable scope) false false "touch ran"
                            Expect.isError result target
                            Expect.isFalse (File.Exists(dir.Path "repo/ran")) "refused before launch"
                        }

                    do! refuse (host.Path "repo/.git")
                    do! refuse gitdir
                    let moduleRoot = host.Dir "repo/child"
                    let other = host.Dir "other/.git"
                    host.Write "other/.git/HEAD" "ref: refs/heads/main" |> ignore
                    host.Write "repo/child/.git" ("gitdir: " + other) |> ignore

                    Directory.CreateSymbolicLink(host.Path "repo/.git/modules", host.Path "other")
                    |> ignore

                    let! redirected =
                        launch
                            (SandboxPolicy.WorkspaceWritable { scope with workspace = moduleRoot })
                            false
                            false
                            "true"

                    Expect.isError redirected "a symlink cannot establish submodule ownership"
                    let backlink = Path.Combine(gitdir, "gitdir")
                    let replacement = host.Write "link-target" (dir.Path "repo/.git")
                    File.Delete backlink
                    File.CreateSymbolicLink(backlink, replacement) |> ignore
                    do! refuse gitdir
                    let tempLinked = dir.Path "temporary"
                    Galatea.GitFixture.run tempRepo [ "worktree"; "add"; "--detach"; tempLinked ]

                    let! result =
                        launch
                            (SandboxPolicy.WorkspaceWritable { scope with workspace = tempLinked })
                            false
                            false
                            "true"

                    Expect.isError result "no external metadata from host temp"
                }
            confined "standard and linked Git metadata stays read-only at host paths"
            <| fun dir scope _ launch ->
                task {
                    use host = TempDir.UnderArtifacts()
                    let main = initGit host
                    let linked = dir.Path "galatea/worktrees/linked"
                    Galatea.GitFixture.run main [ "worktree"; "add"; "--detach"; linked ]
                    File.WriteAllText(Path.Combine(linked, "sub/tracked"), "linked-only")
                    let common = host.Path "repo/.git"

                    for workspace in [ main; linked ] do
                        let s = { scope with workspace = workspace }

                        let! result =
                            launch
                                (SandboxPolicy.WorkspaceWritable s)
                                false
                                false
                                $"""set -e
test "$(git rev-parse --show-toplevel)" = '{workspace}'
git status --short
git diff
git log -1 --oneline
test "$(git rev-parse --path-format=absolute --git-common-dir)" = '{common}'
if touch '{common}/hooks/pre-commit'; then exit 21; fi
if touch "$(git rev-parse --absolute-git-dir)/bad"; then exit 22; fi
if git commit --allow-empty -m blocked; then exit 23; fi"""

                        let output = success result
                        Expect.stringContains output "initial" "readable history"
                        Expect.equal (output.Contains("+linked-only")) (workspace = linked) "tracked worktree-only diff"

                        Expect.isTrue
                            (output.Contains("Read-only file system")
                             || output.Contains("Operation not permitted")
                             || output.Contains("Permission denied"))
                            output
                }
            confined "subdirectory discovers Git metadata without mounting parent sources"
            <| fun _ scope _ launch ->
                task {
                    use host = TempDir.UnderArtifacts()
                    let main = initGit host
                    let sub = host.Path "repo/sub"
                    host.Write "repo/sub/tracked" "sub-only" |> ignore

                    let! result =
                        launch
                            (SandboxPolicy.WorkspaceWritable { scope with workspace = sub })
                            false
                            false
                            $"""set -e
test "$(git rev-parse --show-toplevel)" = '{main}'
test ! -r ../parent-only
git status --short
git diff -- tracked
git log -1 --oneline
if touch ../.git/bad; then exit 22; fi"""

                    let output = success result
                    Expect.stringContains output "+sub-only" "tracked changes"
                    Expect.stringContains output "initial" "history"
                }
            confined "bare-backed worktrees and submodules import only verified Git metadata"
            <| fun dir scope _ launch ->
                task {
                    use host = TempDir.UnderArtifacts()
                    let main = initGit host
                    let bare = host.Path "project.git"
                    let linked = dir.Path "linked"
                    let submodule = host.Path "repo/module"
                    let git = Galatea.GitFixture.run main
                    git [ "clone"; "--bare"; main; bare ]
                    Galatea.GitFixture.run bare [ "worktree"; "add"; "--detach"; linked ]
                    git [ "-c"; "protocol.file.allow=always"; "submodule"; "add"; bare; "module" ]

                    for workspace, common in [ linked, bare; submodule, host.Path "repo/.git/modules/module" ] do
                        let! result =
                            launch
                                (SandboxPolicy.WorkspaceWritable { scope with workspace = workspace })
                                false
                                false
                                $"""set -e
test "$(git rev-parse --show-toplevel)" = '{workspace}'
test "$(git rev-parse --path-format=absolute --git-common-dir)" = '{common}'
git status --short
git diff
git log -1 --oneline
test ! -r ../parent-only
if touch .git; then exit 21; fi
if touch '{common}/bad'; then exit 22; fi
if touch "$(git rev-parse --absolute-git-dir)/bad"; then exit 23; fi"""

                        Expect.stringContains (success result) "initial" "history"
                }
            confined "user dotnet and PATH tools are available read-only without home credentials"
            <| fun dir scope table _ ->
                task {
                    let sdk = Path.GetFullPath("../../..", RuntimeEnvironment.GetRuntimeDirectory())
                    let user = dir.Dir "host-user"
                    let key = dir.Write "host-user/.ssh/id_rsa" "private"
                    let bin = dir.Dir "host-user/bin"
                    let script = dir.Write "host-user/bin/build-test" "#!/bin/sh\necho user-tool\n"
                    File.SetUnixFileMode(script, enum<UnixFileMode> 0o700)

                    let search =
                        String.concat ":" [ sdk; bin; user; Path.Combine(user, ".ssh"); "/usr/bin"; "/bin" ]

                    let cmd =
                        $"""set -e
test ! -r '{key}'
if touch '{bin}/bad'; then exit 26; fi
build-test
dotnet --version"""

                    let req =
                        { request dir cmd with
                            cwd = scope.workspace
                            env =
                                env
                                    .Add("HOME", user)
                                    .Add("PATH", search)
                                    .Add("DOTNET_ROOT", sdk)
                                    .Add("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
                        }

                    let! result =
                        table.Exec(req, ct, ExecutionPlan.Confined(SandboxPolicy.WorkspaceWritable scope))

                    let output = success result
                    Expect.stringContains output "user-tool" "user PATH executable"
                    Expect.stringContains output (string Environment.Version.Major + ".") "real dotnet SDK"
                }
            confined "PTY retains its controlling terminal"
            <| fun _ s table launch ->
                task {
                    if not (Sandbox.checkPty ()) then
                        skiptest "Host does not support safe PTY execution"

                    let! result =
                        launch (SandboxPolicy.WorkspaceWritable s) true false "test -t 0 && echo attached >/dev/tty"

                    Expect.stringContains (success result) "attached" "controlling terminal"
                    Expect.isTrue (table.TryGetContext((ok result).procId).Value.confined) "context"
                }
            confined "non-PTY kill reaps detached grandchildren"
            <| fun _ s table launch ->
                task {
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux PID namespaces"

                    let delay = $"60.{Random.Shared.Next(10000000, 99999999)}"

                    let! result =
                        launch
                            (SandboxPolicy.WorkspaceWritable s)
                            false
                            true
                            $"(setsid sleep {delay} </dev/null >/dev/null 2>&1 &); echo ready; read line"

                    let id = (ok result).procId
                    do! waitFor table id "ready"
                    let mutable pid = None

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 4.)
                            (fun _ ->
                                try
                                    pid <- detachedPid delay
                                with :? IOException ->
                                    ()

                                Task.FromResult pid.IsSome)
                            "identified detached sleep by host PID"

                    let! killed = table.Kill(id, 50)
                    ok killed |> ignore

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 4.)
                            (fun _ -> Task.FromResult(gone pid.Value))
                            "detached process reaped"
                }
            confined "failed mount cannot retry on the host"
            <| fun dir s _ launch ->
                task {
                    let missing = dir.Path "absent"
                    let file = dir.Write "file" "not a directory"
                    let link = Directory.CreateSymbolicLink(dir.Path "alias", dir.Dir "write")

                    for broken in
                        [
                            { s with addDirs = [ missing, false ] }
                            { s with addDirs = [ file, true ] }
                            { s with
                                addDirs = [ link.FullName, false ]
                            }
                            { s with workspace = missing }
                            { s with
                                shared = missing
                                writable = Path.Combine(missing, "agent")
                            }
                            { s with
                                writable = Path.Combine(s.shared, "absent")
                            }
                        ] do
                        let! result =
                            launch (SandboxPolicy.WorkspaceWritable broken) false false "touch escaped"

                        Expect.isError result "invalid mount refused before spawning"

                    Expect.isFalse (File.Exists(dir.Path "repo/escaped")) "no direct retry"
                }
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
                            (fun () -> task { let! _ = table.Exec(req, ct, ExecutionPlan.Direct) in return () })
                            "first failure propagates"

                    let! next = table.Exec(req, ct, ExecutionPlan.Direct)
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

                    let! started =
                        Array.init 72 (fun _ -> table.Exec(req, ct, ExecutionPlan.Direct))
                        |> Task.WhenAll

                    let ids = started |> Array.map (fun result -> (ok result).procId)
                    Expect.equal (table.ListActive().Length) ids.Length "all waiting for stdin"

                    let! results =
                        ids
                        |> Array.map (fun id -> table.Send(id, "done\n", true, 5000, ct))
                        |> Task.WhenAll

                    for result in results do
                        Expect.equal (ok result).status (ProcessStatus.Exited 0) "clean exit"

                    let! more =
                        Array.init 200 (fun _ -> table.Exec(request dir "exit 0", ct, ExecutionPlan.Direct))
                        |> Task.WhenAll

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
                            ct,
                            ExecutionPlan.Direct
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
                            ct,
                            ExecutionPlan.Direct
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

                    let! run =
                        table.Exec(request dir "pwd; echo err >&2; env; yes | head -n 1", ct, ExecutionPlan.Direct)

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

                    let! failed =
                        table.Exec({ req with cwd = tmp.Path "missing" }, ct, ExecutionPlan.Direct)

                    Expect.isError failed "child did not start"
                    let! next = table.Exec(req, ct, ExecutionPlan.Direct)
                    Expect.equal (ok next).status (ProcessStatus.Exited 0) "slot available"
                }

            testCaseTask "foreground cancellation joins the launched child before releasing its slot"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable(maxConcurrent = 1)
                    use cancel = new CancellationTokenSource()

                    let work =
                        table.Exec(request dir "echo $$ ready; exec sleep 30", cancel.Token, ExecutionPlan.Direct)

                    let id = (List.exactlyOne (table.ListActive())).procId
                    do! waitFor table id "ready"
                    let pid = int (table.TryGetContext(id).Value.recentOutput.Split(' ')[0])
                    cancel.Cancel()

                    do!
                        throwsTask<OperationCanceledException>
                            (fun () -> task { let! _ = work.WaitAsync(TimeSpan.FromSeconds 3.) in return () })
                            "propagated cancellation"

                    assertReaped pid
                    let! next = table.Exec(request dir "echo done", ct, ExecutionPlan.Direct)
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

                    let! start = table.Exec(req, ct, ExecutionPlan.Direct)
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

                    let! start = table.Exec(req, ct, ExecutionPlan.Direct)
                    let id = (ok start).procId
                    Expect.equal (ok start).status ProcessStatus.Running "background"
                    Expect.equal (List.exactlyOne (table.ListActive())).procId id "active process"
                    let! refused = table.Exec(req, ct, ExecutionPlan.Direct)
                    Expect.isError refused "concurrency cap"
                    do! waitFor table id "ready"
                    let! stalled = table.Wait(id, 2000, Some 40, ct)
                    Expect.equal (ok stalled).status ProcessStatus.Stalled "quiet window"
                    let! sent = table.Send(id, "pipe-data", true, 3000, ct)
                    Expect.equal (ok sent).status (ProcessStatus.Exited 0) "EOF"
                    Expect.stringContains (ok sent).output "pipe-data" "data returned"
                    let! next = table.Exec(request dir "exit 4", ct, ExecutionPlan.Direct)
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
                            ct,
                            ExecutionPlan.Direct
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
                            ct,
                            ExecutionPlan.Direct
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
                                        ct,
                                        ExecutionPlan.Direct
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
                    let! closed = table.Exec(request dir "true", ct, ExecutionPlan.Direct)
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

                    let! start = table.Exec(req, ct, ExecutionPlan.Direct)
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
            testCaseTask "exit frees all rings and retains unread output exactly until the next wait"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    use table = new ProcessTable()

                    let cmd =
                        "read line; while [ ! -f go ]; do sleep 0.01; done; head -c 70000 /dev/zero; printf %s \"$line\""

                    let! start =
                        table.Exec(
                            { request dir cmd with
                                background = true
                            },
                            ct,
                            ExecutionPlan.Direct
                        )

                    let id = (ok start).procId
                    let! sent = table.Send(id, "tail\n", false, 0, ct)
                    Expect.equal (ok sent).output "" "output gated until after send"
                    Expect.equal (table.TryGetBufferUsage id) (Some(73728, 0)) "live capacity"
                    dir.Write "go" "" |> ignore

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun _ -> Task.FromResult(table.ListActive().IsEmpty))
                            "exit"

                    Expect.equal (table.TryGetBufferUsage id) (Some(0, 65536)) "only unread text remains"
                    let! first = table.Wait(id, 0, None, ct)
                    let reply = ok first
                    Expect.equal reply.status (ProcessStatus.Exited 0) "exited"
                    Expect.equal reply.output (String('\000', 65532) + "tail") "unread suffix"
                    Expect.isTrue reply.truncated "lost prefix reported"
                    Expect.equal (table.TryGetBufferUsage id) (Some(0, 0)) "snapshot consumed"
                    let! second = table.Wait(id, 0, None, ct)
                    Expect.equal ((ok second).output, (ok second).truncated) ("", false) "drained"
                    let context = table.TryGetContext(id).Value
                    Expect.equal context.recentStdin "tail\n" "stdin retained"
                    Expect.equal context.recentOutput (String('\000', 4092) + "tail") "output retained"
                    Expect.equal (FileInfo reply.logPath).Length 70004L "complete disk log"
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
                            ct,
                            ExecutionPlan.Direct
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

                    let! run =
                        table.Exec(request dir "head -c 4194304 /dev/zero; printf drained", ct, ExecutionPlan.Direct)

                    let r = ok run
                    Expect.equal r.status (ProcessStatus.Exited 0) "no pipe deadlock"
                    Expect.equal (table.TryGetBufferUsage r.procId) (Some(0, 0)) "foreground drained on exit"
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
                            ct,
                            ExecutionPlan.Direct
                        )

                    Expect.isError missing "missing cwd fails"
                    Expect.isEmpty (table.ListActive()) "failed launch not active"
                    Expect.isEmpty (changes.ToArray()) "no phantom events"

                    let! ran = table.Exec(request dir "true", ct, ExecutionPlan.Direct)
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
