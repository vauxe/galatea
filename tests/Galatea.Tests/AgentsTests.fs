module Galatea.Tests.AgentsTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea
open Galatea.Core
open Galatea.Engine
open Galatea.Tests.EngineFixture

let private ct = CancellationToken.None
let private env = Config.currentLaunchEnv ()
let private timeout = TimeSpan.FromSeconds 8.

let private signal<'a> () =
    TaskCompletionSource<'a>(TaskCreationOptions.RunContinuationsAsynchronously)

let importRevision path branch changes =
    task {
        let data =
            $"commit refs/heads/{branch}\ncommitter Engine Tests <test@example.invalid> 1700000000 +0000\ndata 4\ntest\n{changes}\ndone\n"

        let! result =
            Process.runDirect
                {
                    command = "git"
                    args = [ "fast-import"; "--quiet" ]
                    cwd = path
                    env = env.Add("GIT_CONFIG_NOSYSTEM", "1").Add("GIT_CONFIG_GLOBAL", "/dev/null")
                    stdin = bytes data
                    timeoutMs = 5000
                    maxOutputBytes = 4096
                }
                ct

        let imported = ok result
        Expect.equal imported.exitCode 0 (Text.Encoding.UTF8.GetString imported.stderr)
    }

let initRepo path =
    GitFixture.run path [ "init"; "-q"; "-b"; "main" ]
    importRevision path "main" ""

let private session (tmp: TempDir) =
    let m =
        {
            id = "root"
            role = SessionRole.Root
            parentId = None
            childName = None
            title = "test"
            cwd = tmp.Dir "repo"
            readOnly = false
            template = None
            addDirs = []
            model = "test"
            autonomy = Autonomy.Ask
            worktree = None
            createdAt = DateTimeOffset.UtcNow
            updatedAt = DateTimeOffset.UtcNow
        }

    use _writer = SessionWriter.Create(tmp.Root, m) |> ok
    m

let private spawn name =
    {
        name = name
        task = name
        template = None
        context = SpawnContext.Fresh
        worktree = false
        cwd = None
        model = None
        readOnly = false
        autonomy = Some Autonomy.Full
    }

let private wait (agents: AgentTree) mode =
    agents.Wait(None, mode, None, ct).WaitAsync timeout

let tests =
    testList
        "integration.agents"
        [
            testCaseTask "a full child queue refuses send immediately and still accepts cancellation"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let mutable push = fun (_: ChildCommand) -> Delivery.Closed

                    let run _ (_: ChildControl) (token: CancellationToken) =
                        task {
                            do! Task.Delay(Timeout.Infinite, token)
                            return Outcome.Cancelled
                        }

                    use tree =
                        new AgentTree(
                            tmp.Root,
                            env,
                            session tmp,
                            0,
                            [],
                            run,
                            (fun _ send -> push <- send.Push),
                            ignore,
                            ct
                        )

                    let! created = tree.Spawn(spawn "busy")
                    Expect.isOk created "launched with one queued input"

                    for _ in 2 .. Agents.steerCapacity do
                        Expect.equal (push (ChildCommand.Steer "notice")) Delivery.Accepted "fill"

                    Expect.equal (push (ChildCommand.Steer "extra")) Delivery.QueueFull "user backpressure"

                    try
                        let! refused = tree.Send("busy", "extra").WaitAsync(TimeSpan.FromSeconds 1.)
                        Expect.equal refused (Error "Child steering queue full.") "no wait or cold launch"
                        Expect.equal (tree.Active().Length) 1 "run still alive"
                    finally
                        push ChildCommand.Cancel |> ignore

                    let! ended = wait tree WaitMode.All
                    Expect.equal ended [ "busy", Outcome.Cancelled ] "cancellation bypasses queue"
                }

            testCaseTask "the root child limit covers spawn and cold send and returns slots on exit"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = session tmp
                    let index = Agents.childIndex tmp.Root root.id None

                    let run _ (_: ChildControl) _ =
                        Task.FromResult(Outcome.Finished "done")

                    use tree =
                        new AgentTree(tmp.Root, env, root, 0, [], run, (fun _ _ -> ()), ignore, ct, index = index)

                    let! initial = tree.Spawn(spawn "known")
                    Expect.isOk initial "spawn"
                    let! _ = wait tree WaitMode.All

                    for _ in 1 .. Agents.maxActiveChildren do
                        Expect.isTrue (index.tryReserve ()) "root capacity available"

                    let! full = tree.Spawn(spawn "new")
                    let! cold = tree.Send("known", "wake")
                    Expect.equal full (Error "Active child limit reached.") "spawn refused"
                    Expect.equal cold (Error "Active child limit reached.") "cold send refused"
                    index.release ()
                    let! next = tree.Spawn(spawn "new")
                    Expect.isOk next "retry after slot released"
                    let! _ = wait tree WaitMode.All
                    let! woke = tree.Send("known", "retry")
                    Expect.isOk woke "reused after completion"
                }

            testCaseTask "1024 concurrent children receive user and parent messages before Wait All"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    UnixFileStatus.raiseOpenFileLimit ()
                    let count = 1024
                    let deadline = TimeSpan.FromSeconds 30.
                    let ready, release = signal<unit>(), signal<unit>()
                    let mutable started = 0
                    let controls = Collections.Generic.Dictionary<string, ChildCommand -> Delivery>()
                    let register (m: SessionMeta) (control: ChildControl) = controls.Add(m.title, control.Push)

                    let run (m: SessionMeta) (child: ChildControl) (token: CancellationToken) =
                        task {
                            let drain = child.Drain
                            use writer = SessionWriter.OpenExisting(tmp.Root, m.id) |> ok |> fst
                            let input = drain DrainMode.Continue |> List.exactlyOne
                            let! _ = writer.Append(Event.Input(Notice, input, []))

                            if Interlocked.Increment(&started) = count then
                                ready.SetResult()

                            do! release.Task.WaitAsync token

                            Expect.equal
                                (drain DrainMode.Continue)
                                [ "[from user]: broadcast"; "[from parent]: ping" ]
                                m.title

                            let! _ = writer.Append(Event.ModelTurn(TurnContent.FinalText [], None))
                            return Outcome.Finished input
                        }

                    use tree =
                        new AgentTree(tmp.Root, env, session tmp, 0, [], run, register, ignore, ct)

                    let timer = Diagnostics.Stopwatch.StartNew()
                    let names = Array.init count (fun i -> $"worker-{i}")
                    let! spawned = names |> Array.map (spawn >> tree.Spawn) |> Task.WhenAll

                    for result in spawned do
                        ignore (ok result)

                    do! ready.Task.WaitAsync deadline
                    Expect.equal (tree.Active().Length) count "all children are at the barrier together"
                    let waiting = tree.Wait(None, WaitMode.All, None, ct)

                    for name in names do
                        Expect.equal (controls[name](ChildCommand.Steer "broadcast")) Delivery.Accepted name
                        let! sent = tree.Send(name, "ping")
                        ok sent

                    Expect.isFalse waiting.IsCompleted "nothing released early"
                    release.SetResult()
                    let! results = waiting.WaitAsync deadline
                    timer.Stop()
                    Expect.equal results.Length count "all completions observed"
                    Expect.equal (results |> List.map fst |> Set.ofList) (Set.ofArray names) "no omissions"

                    for name, outcome in results do
                        Expect.equal outcome (Outcome.Finished name) name

                    Expect.isEmpty (tree.Active()) "all joined"
                    printfn "1024 concurrent children from spawn through Wait All in %d ms" timer.ElapsedMilliseconds
                }

            testCaseTask "a child metadata exception rolls back the checkout and frees its reservation"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = session tmp
                    do! initRepo root.cwd

                    let run _ _ _ =
                        Task.FromResult(Outcome.Finished "done")

                    use tree = new AgentTree(tmp.Root, env, root, 0, [], run, ct)

                    let req =
                        { spawn "worker" with
                            worktree = true
                            model = Some(String('x', 1048576))
                        }

                    do!
                        Galatea.TestSupport.throwsTask<ArgumentException>
                            (fun () -> task { let! _ = tree.Spawn req in return () })
                            "metadata exceeds the limit"

                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "worktrees")) "no leaked checkout"
                    let! retry = tree.Spawn(spawn "worker")
                    Expect.isOk retry "name released"
                }

            testCaseTask "parallel worktree adds reserve names without blocking live siblings or stop"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    do! initRepo m.cwd

                    let git =
                        tmp.Write
                            "bin/git"
                            """#!/bin/sh
PATH=${PATH#*:}
case " $* " in
  *" worktree add "*)
    git "$@" || exit $?
    if [ -e fail-add ]; then exit 1; fi
    echo started >> started
    while [ ! -e release ]; do /bin/sleep 0.01; done
    exit 0
    ;;
  *" worktree remove "*) if [ -e fail-add ]; then exit 1; fi ;;
  *" worktree prune "*) echo prune >> pruned ;;
esac
exec git "$@"
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let host = env.Add("PATH", tmp.Path "bin" + ":" + env["PATH"])
                    let ready = signal<unit>()

                    let run _ (drain: DrainMode -> string list) token =
                        task {
                            ignore (drain DrainMode.Continue)
                            ready.SetResult()
                            do! Task.Delay(Timeout.Infinite, token)
                            return Outcome.Cancelled
                        }

                    use tree = new AgentTree(tmp.Root, host, m, 0, [], run, ct)
                    let! live = tree.Spawn(spawn "live")
                    do! ready.Task.WaitAsync timeout

                    let add name =
                        tree.Spawn { spawn name with worktree = true }

                    let jobs = [| add "one"; add "two" |]

                    try
                        let bothStarted _ =
                            let path = tmp.Path "repo/started"
                            Task.FromResult(File.Exists path && (File.ReadAllLines path).Length = 2)

                        do! TestSupport.waitUntil timeout bothStarted "both git worktree adds started"
                        Expect.equal (Directory.GetDirectories(tmp.Path "worktrees")).Length 2 "checkouts exist"

                        for checkout in Directory.GetDirectories(tmp.Path "worktrees") do
                            File.WriteAllText(Path.Combine(checkout, "unpublished"), "dirty")

                        let! sent = tree.Send("live", "ping").WaitAsync timeout
                        ok sent
                        Expect.equal (tree.Active()) [ "live", (ok live).id ] "only existing sibling visible"
                        let! duplicate = (add "one").WaitAsync timeout
                        Expect.equal duplicate (Error "Name already in use. Use send.") "pending duplicate"
                        let! pending = tree.Wait(None, WaitMode.Any, Some 0, ct).WaitAsync timeout
                        Expect.isEmpty pending "wait remains responsive"
                        let! killed = tree.Kill("live").WaitAsync timeout
                        ok killed
                        do! tree.StopAsync().WaitAsync timeout
                    finally
                        tmp.Write "repo/release" "" |> ignore

                    let! results = (Task.WhenAll jobs).WaitAsync timeout

                    for result in results do
                        Expect.equal result (Error "Parent stopped.") "stopped during checkout"

                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "worktrees")) "abandoned checkouts removed"
                    Expect.equal (Journal.listSessions tmp.Root false |> ok |> List.length) 2 "no pending metadata"

                    File.Delete(tmp.Path "repo/release")
                    use stopped = new CancellationTokenSource()
                    use next = new AgentTree(tmp.Root, host, m, 0, [], run, stopped.Token)
                    let pending = next.Spawn { spawn "one" with worktree = true }

                    try
                        do!
                            TestSupport.waitUntil
                                timeout
                                (fun _ -> Task.FromResult((File.ReadAllLines(tmp.Path "repo/started")).Length = 3))
                                "checkout created before cancellation"

                        let checkout = Directory.GetDirectories(tmp.Path "worktrees") |> Array.exactlyOne
                        File.WriteAllText(Path.Combine(checkout, "partial"), "incomplete")
                        stopped.Cancel()
                        let! cancelled = pending.WaitAsync timeout
                        Expect.equal cancelled (Error "Parent stopped.") "cancellation while git is running"
                        Expect.isEmpty (Directory.GetDirectories(tmp.Path "worktrees")) "cancelled checkout removed"
                    finally
                        tmp.Write "repo/release" "" |> ignore

                    tmp.Write "repo/fail-add" "" |> ignore
                    let! failed = Agents.createWorktree tmp.Root m.cwd "failed" None host ct
                    Expect.isError failed "add failed after writing the checkout"
                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "worktrees")) "partial directory removed"
                    Expect.equal (File.ReadAllLines(tmp.Path "repo/pruned")).Length 2 "both rollbacks prune"
                }

            testCaseTask "Git status reports command and directory failures through the cache"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let git = tmp.Write "git" "#!/bin/sh\necho status-failed >&2\nexit 1\n"
                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let host = env.Add("PATH", tmp.Root)
                    let! raw = Agents.gitDirtyFiles tmp.Root host ct
                    Expect.equal raw (Error "status-failed") "stderr retained"
                    let lookup = Agents.cachedGitDirtyFiles (ModifiedTracker()) host ct
                    let! cached = lookup tmp.Root ct
                    Expect.equal cached raw "no clean fallback"
                    let! missing = lookup (tmp.Path "missing") ct
                    Expect.isError missing "directory lookup failed"
                }

            testCaseTask "Git file candidates share one bounded listing per repository and revision"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let bin = tmp.Dir "bin"

                    let git =
                        tmp.Write
                            "bin/git"
                            """#!/bin/sh
echo "$@" >> calls
while [ ! -e release ]; do /bin/sleep 0.01; done
if [ -e fail ]; then exit 1; fi
if [ -e overflow ]; then head -c 8388609 /dev/zero; exit; fi
case "$*" in
  *"check-ignore -q --no-index -- nested") test -e ignored-now; exit $? ;;
  *"check-ignore -q --no-index -- ignored") exit 0 ;;
esac
printf 'nested/first\000other\000subrepo/\000'
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let tracker = ModifiedTracker()
                    let repo = tmp.Dir "repo"
                    let nested = tmp.Dir "repo/nested"
                    tmp.Dir "repo/.git" |> ignore

                    let lookup =
                        Agents.cachedGitFiles tracker (env.Add("PATH", bin + ":/usr/bin:/bin")) ct

                    let jobs = Array.init 1024 (fun _ -> lookup repo ct)

                    tmp.Write "repo/release" "" |> ignore
                    let! all = Task.WhenAll jobs

                    let calls () =
                        File.ReadAllLines(tmp.Path "repo/calls")

                    Expect.equal
                        (calls ())
                        [|
                            "--no-pager -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.sshCommand=false ls-files --cached --others --exclude-standard -z"
                        |]
                        "one safe invocation"

                    let paths =
                        [
                            for name in [ "nested/first"; "other" ] ->
                                Path.GetRelativePath("/", Path.Combine(repo, name))
                        ]

                    Expect.isTrue
                        (Array.forall ((=) (SearchCandidates.GitFiles paths)) all)
                        "no nested directory entries"

                    let! scoped = Array.init 1024 (fun _ -> lookup nested ct) |> Task.WhenAll

                    Expect.isTrue
                        (Array.forall ((=) (SearchCandidates.GitFiles [ paths.Head ])) scoped)
                        "scoped to child"

                    Expect.equal
                        (calls () |> Array.tail)
                        [|
                            "--no-pager -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.sshCommand=false check-ignore -q --no-index -- nested"
                        |]
                        "one safe check per directory"

                    for target in [ tmp.Dir "repo/ignored"; tmp.Write "repo/single" ""; tmp.Dir "extra" ] do
                        let! result = lookup target ct
                        Expect.equal result SearchCandidates.Walk "walk explicit scope"

                    Expect.equal (calls ()).Length 3 "one listing, two different directory checks"
                    tracker.Record(tmp.Write "repo/ignored-now" "")
                    let! ignored = lookup nested ct
                    Expect.equal ignored SearchCandidates.Walk "revision invalidates the ignore decision and listing"
                    Expect.equal (calls ()).Length 5 "two refreshed probes"

                    for file, expected in [ "overflow", SearchCandidates.TruncatedWalk; "fail", SearchCandidates.Walk ] do
                        tracker.Record(tmp.Write ("repo/" + file) "")
                        let! result = lookup repo ct
                        Expect.equal result expected "only an overflowing listing marks the walk incomplete"

                    Expect.equal (calls ()).Length 7 "each edit invalidates"
                }

            testCaseTask "Git status is single-flight per canonical directory and refreshed on every edit"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let bin = tmp.Dir "bin"

                    let git =
                        tmp.Write
                            "bin/git"
                            """#!/bin/sh
echo started >> calls
while [ ! -e release ]; do /bin/sleep 0.01; done
printf '?? %s\n' "$(cat version)"
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let tracker = ModifiedTracker()

                    let lookup =
                        Agents.cachedGitDirtyFiles tracker (env.Add("PATH", bin + ":/usr/bin:/bin")) ct

                    let alias = tmp.Path "alias"
                    Directory.CreateSymbolicLink(alias, tmp.Root) |> ignore
                    tmp.Write "version" "first" |> ignore

                    let jobs =
                        Array.init 80 (fun i -> lookup (if i % 2 = 0 then tmp.Root else alias) ct)

                    let count () =
                        (File.ReadAllLines(tmp.Path "calls")).Length

                    use stopped = new CancellationTokenSource()
                    let cancelled = lookup tmp.Root stopped.Token
                    stopped.Cancel()

                    try
                        do!
                            Galatea.TestSupport.throwsTask<OperationCanceledException>
                                (fun () -> task { let! _ = cancelled in return () })
                                "one waiter cancels"
                    finally
                        tmp.Write "release" "" |> ignore

                    let! snapshots = (Task.WhenAll jobs).WaitAsync timeout

                    for files in snapshots do
                        Expect.equal files (Ok [ "first" ]) "shared result"

                    Expect.equal (count ()) 1 "one process"
                    tmp.Write "version" "second" |> ignore
                    let! cached = lookup tmp.Root ct
                    Expect.equal cached (Ok [ "first" ]) "short TTL"

                    for name in [ "second"; "third" ] do
                        let prior = tracker.Revision
                        tmp.Write "version" name |> ignore
                        tracker.Record(tmp.Path "version")
                        Expect.equal tracker.Revision (prior + 1L) "same path also invalidates"
                        let! next = lookup tmp.Root ct
                        Expect.equal next (Ok [ name ]) "immediate refresh"

                    Expect.equal (count ()) 3 "one process per revision"
                }

            testCaseTask "Git status replaces a cancelled turn before its process is reaped"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use owner = new CancellationTokenSource()

                    let git =
                        tmp.Write
                            "git"
                            """#!/bin/sh
if [ -e started ]; then echo '?? fresh'; exit; fi
: > started
exec /bin/sleep 30
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)

                    let lookup =
                        Agents.cachedGitDirtyFiles (ModifiedTracker()) (env.Add("PATH", tmp.Root))

                    let first = lookup owner.Token tmp.Root ct

                    do!
                        TestSupport.waitUntil
                            timeout
                            (fun _ -> Task.FromResult(File.Exists(tmp.Path "started")))
                            "first status in flight"

                    // Cancellation callbacks run newest first, before the linked process token is cancelled.
                    let mutable second = Task.FromResult(Ok [])
                    use _start = owner.Token.Register(fun () -> second <- lookup ct tmp.Root ct)
                    owner.Cancel()

                    do!
                        TestSupport.throwsTask<OperationCanceledException>
                            (fun () -> task { let! _ = first.WaitAsync timeout in return () })
                            "first turn cancelled"

                    let! files = second.WaitAsync timeout
                    Expect.equal files (Ok [ "fresh" ]) "second turn has its own status"
                }

            testCaseTask "disposal drains queued Spawn and Send callers before releasing controls"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let started, release = signal<unit>(), signal<unit>()

                    let run _ _ _ =
                        task {
                            started.SetResult()
                            do! release.Task.WaitAsync timeout
                            return Outcome.Cancelled
                        }

                    let tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, ct)
                    let! child = tree.Spawn(spawn "busy")
                    ignore (ok child)
                    do! started.Task.WaitAsync timeout
                    let closing = (tree :> IAsyncDisposable).DisposeAsync().AsTask()
                    let spawnNext = tree.Spawn(spawn "next")
                    let send = tree.Send("busy", "ping")
                    Expect.isFalse send.IsCompleted "waiting behind stop"
                    release.SetResult()
                    do! closing.WaitAsync timeout
                    let! spawned = spawnNext.WaitAsync timeout
                    let! sent = send.WaitAsync timeout
                    Expect.equal spawned (Error "Parent stopped.") "no late launch"
                    Expect.equal sent (Error "Agent unavailable.") "no late delivery"
                }

            testCaseTask "slug, duplicate, depth and authority gates. Cancellation joins both generations"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = { session tmp with readOnly = true }
                    let ready = signal<SessionMeta * SessionMeta * bool>()
                    let stopped = signal<unit>()

                    let helper meta _ token =
                        task {
                            use third =
                                new AgentTree(tmp.Root, env, meta, 2, [], (fun _ _ _ -> failtest "depth 3"), token)

                            let! denied = third.Spawn(spawn "deep")
                            let parent = Journal.readMeta (tmp.Path("sessions/" + meta.parentId.Value)) |> ok
                            ready.SetResult(parent, meta, Result.isError denied)

                            try
                                do! Task.Delay(Timeout.Infinite, token)
                                return Outcome.Finished "late"
                            finally
                                stopped.SetResult()
                        }

                    let worker meta _ token =
                        task {
                            use tree = new AgentTree(tmp.Root, env, meta, 1, [], helper, token)
                            let! result = tree.Spawn(spawn "helper")
                            ignore (ok result)
                            let! _ = tree.Wait(None, WaitMode.All, None, token)
                            return Outcome.Cancelled
                        }

                    use root = new AgentTree(tmp.Root, env, m, 0, [], worker, ct)

                    for bad in [ "--orphan"; "../x"; "a..b"; "a\n"; "A"; String.replicate 33 "a" ] do
                        let! denied = root.Spawn(spawn bad)
                        Expect.isError denied bad

                    let! child = root.Spawn(spawn "agent_1")
                    ignore (ok child)
                    let! parent, sub, denied = ready.Task.WaitAsync timeout
                    Expect.isTrue denied "max depth"

                    for item in [ parent; sub ] do
                        Expect.isTrue item.readOnly "read only ancestor"
                        Expect.equal item.autonomy Autonomy.Ask "Ask ancestor"

                    let! duplicate = root.Spawn(spawn "agent_1")
                    Expect.isError duplicate "duplicate"
                    let! killed = root.Kill("agent_1").WaitAsync timeout
                    ignore (ok killed)
                    Expect.isTrue stopped.Task.IsCompleted "helper joined"
                    Expect.isEmpty (root.Active()) "worker joined"
                }

            testCaseTask "a failed cold child scan retries on the same tree after metadata repair"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = session tmp

                    let run _ _ _ =
                        Task.FromResult(Outcome.Finished "done")

                    let broken = tmp.Write "sessions/invalid/meta.json" "partial"
                    use tree = new AgentTree(tmp.Root, env, root, 0, [], run, ct)

                    try
                        let! _ = tree.Spawn(spawn "worker")
                        failtest "corrupt metadata must fail the first scan"
                    with :? IOException ->
                        ()

                    File.Delete broken
                    let! worker = tree.Spawn(spawn "worker")
                    Expect.isOk worker "retry after repair"
                    let! doneRuns = wait tree WaitMode.All
                    Expect.equal doneRuns [ "worker", Outcome.Finished "done" ] "child launched once"
                }

            testCaseTask "a shared child index loads once, separates parents and reloads on a new lease"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = session tmp
                    let index = Agents.childIndex tmp.Root root.id None

                    let tree index parent depth =
                        let run (m: SessionMeta) (_: ChildControl) _ = Task.FromResult(Outcome.Finished m.id)
                        new AgentTree(tmp.Root, env, parent, depth, [], run, (fun _ _ -> ()), ignore, ct, index = index)

                    use first = tree index root 0
                    Expect.isNone (index.tryCached ()) "no scan on construction"
                    let! alpha = first.Spawn(spawn "alpha")
                    let loaded = index.get ()
                    let! beta = first.Spawn(spawn "beta")
                    let! _ = wait first WaitMode.All
                    do! first.StopAndDisposeControlsAsync()

                    let! workers =
                        [| ok alpha; ok beta |]
                        |> Array.map (fun parent ->
                            task {
                                use branch = tree index parent 1
                                let! child = branch.Spawn(spawn "worker")
                                let! _ = wait branch WaitMode.All
                                return parent, (ok child).id
                            })
                        |> Task.WhenAll

                    Expect.notEqual (snd workers[0]) (snd workers[1]) "different parents"

                    for lease, same in [ index, true; Agents.childIndex tmp.Root root.id None, false ] do
                        use next = tree lease root 0
                        let! duplicate = next.Spawn(spawn "alpha")
                        Expect.isError duplicate "persistent name reservation"

                        for parent, id in workers do
                            use branch = tree lease parent 1
                            let! sent = branch.Send("worker", "again")
                            Expect.isOk sent "known during this lease"
                            let! answers = wait branch WaitMode.All
                            Expect.equal answers [ "worker", Outcome.Finished id ] "same child"

                        Expect.equal (obj.ReferenceEquals(loaded, lease.get ())) same "one index per lease"
                }

            testCaseTask "live send, exit drain, idle wake, lost-completion guard and cold restart"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    let ready, release = signal<unit>(), signal<unit>()
                    let finished = signal<unit>()
                    let seen = Collections.Concurrent.ConcurrentQueue<string>()

                    let run (child: SessionMeta) drain _ =
                        task {
                            use writer = SessionWriter.OpenExisting(tmp.Root, child.id) |> ok |> fst
                            let! _ = writer.Append(Event.Input(Notice, "open", []))
                            let inputs = drain DrainMode.Continue

                            for text in inputs do
                                seen.Enqueue text

                            if inputs = [ "one" ] then
                                ready.SetResult()
                                do! release.Task

                                for text in drain DrainMode.Continue do
                                    seen.Enqueue text

                                Expect.isEmpty (drain DrainMode.FinishIfEmpty) "admission closed"
                                finished.SetResult()

                            let! _ = writer.Append(Event.ModelTurn(TurnContent.FinalText [], None))
                            return Outcome.Finished(string (Journal.readEntries writer.SessionDir |> ok |> List.length))
                        }

                    let! id =
                        task {
                            use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)
                            let! child = tree.Spawn(spawn "one")
                            do! ready.Task.WaitAsync timeout
                            let! sent = tree.Send("one", "live")
                            ignore (ok sent)
                            release.SetResult()
                            do! finished.Task.WaitAsync timeout
                            let! race = tree.Send("one", "exit")
                            ignore (ok race)
                            let! _ = wait tree WaitMode.All
                            let id = (ok child).id
                            use _idle = SessionWriter.OpenExisting(tmp.Root, id) |> ok |> fst

                            Expect.sequenceEqual
                                (seen.ToArray())
                                [| "one"; "[from parent]: live"; "[from parent]: exit" |]
                                "exactly once"

                            return id
                        }

                    use next = new AgentTree(tmp.Root, env, m, 0, [], run, ct)
                    let! woke = next.Send("one", "resume")
                    ignore (ok woke)
                    let! resumed = wait next WaitMode.Any
                    Expect.equal resumed [ "one", Outcome.Finished "6" ] "continued on same journal"
                    Expect.equal (Journal.readEntries (tmp.Path("sessions/" + id)) |> ok |> List.length) 6 "same id"
                }

            testCaseTask "child user steering at FinalText share one loop and step limit"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let mutable push = fun (_: ChildCommand) -> Delivery.Closed
                    let mutable launches = 0
                    let s = Fixtures.Scenario([], [ Fixtures.final "first"; Fixtures.final "second" ])

                    let run _ (child: ChildControl) token =
                        launches <- launches + 1

                        let inputs mode =
                            if mode = DrainMode.FinishIfEmpty then
                                let command =
                                    if s.Requests.Length = 1 then
                                        ChildCommand.Steer "early"
                                    else
                                        ChildCommand.Steer "late"

                                Expect.equal (push command) Delivery.Accepted "still accepting until final drain"

                            child.Drain mode |> List.map (fun text -> Notice, text, [])

                        s.Run({ s.Ports with drainInputs = inputs }, maxSteps = 2, ct = token)

                    let register _ (control: ChildControl) = push <- control.Push

                    use tree =
                        new AgentTree(tmp.Root, env, session tmp, 0, [], run, register, ignore, ct)

                    let! spawned = tree.Spawn(spawn "worker")
                    Expect.isOk spawned "spawn"
                    let! completed = wait tree WaitMode.All
                    Expect.equal completed [ "worker", Outcome.Exhausted ] "no fresh step budget"
                    Expect.equal launches 1 "single run"
                    Expect.equal s.Notices [ "worker"; "[from user]: early"; "[from user]: late" ] "accepted in order"

                    Expect.equal
                        (List.last s.Requests[1].messages)
                        (Message.Prompt(Notice, "[from user]: early", []))
                        "delivered"

                    Expect.equal (push (ChildCommand.Steer "offline")) Delivery.Closed "closed on exhaustion"
                }

            testCaseTask "send waits for a linked cancellation even before the child closes its queue"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use parent = new CancellationTokenSource()
                    let stopping, release = signal<unit>(), signal<unit>()

                    let run _ drain (token: CancellationToken) =
                        task {
                            ignore (drain DrainMode.Continue)
                            use _cancel = token.Register(fun () -> stopping.TrySetResult() |> ignore)
                            do! release.Task.WaitAsync timeout
                            return Outcome.Cancelled
                        }

                    use tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, parent.Token)
                    let! child = tree.Spawn(spawn "worker")
                    Expect.isOk child "spawn"
                    parent.Cancel()
                    do! stopping.Task.WaitAsync timeout
                    let send = tree.Send("worker", "too late")

                    try
                        Expect.isFalse send.IsCompleted "join before reporting delivery"
                    finally
                        release.TrySetResult() |> ignore

                    let! sent = send.WaitAsync timeout
                    Expect.isError sent "cancelled parent cannot restart the child"
                }

            testCaseTask "killing a child with 1024 unread messages still permits a new turn"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let ready = signal<unit>()

                    let run _ (drain: DrainMode -> string list) token =
                        task {
                            let input = drain DrainMode.Continue |> List.exactlyOne

                            if input = "worker" then
                                ready.SetResult()
                                do! Task.Delay(Timeout.Infinite, token)

                            return Outcome.Finished input
                        }

                    use tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, ct)
                    let! child = tree.Spawn(spawn "worker")
                    ignore (ok child)
                    do! ready.Task.WaitAsync timeout

                    for _ in 1..1024 do
                        let! sent = tree.Send("worker", "pending")
                        ignore (ok sent)

                    let! killed = tree.Kill "worker"
                    ignore (ok killed)
                    let! sent = tree.Send("worker", "resume").WaitAsync timeout
                    ignore (ok sent)
                    let! both = wait tree WaitMode.All

                    Expect.equal
                        both
                        [
                            "worker", Outcome.Cancelled
                            "worker", Outcome.Finished "[from parent]: resume"
                        ]
                        "resumed"
                }

            testCaseTask "unfiltered Any drains 256 simultaneous runs exactly once across racing waiters"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let release = signal<unit>()
                    let names = [ for i in 1..256 -> $"worker-{i}" ]

                    let run (child: SessionMeta) _ (token: CancellationToken) =
                        task {
                            do! release.Task.WaitAsync token
                            return Outcome.Finished child.title
                        }

                    use tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, ct)

                    for name in names do
                        let! spawned = tree.Spawn(spawn name)
                        Expect.isOk spawned name

                    Expect.equal (tree.Active().Length) names.Length "all pending"
                    let! timedOut = tree.Wait(None, WaitMode.Any, Some 1, ct)
                    Expect.isEmpty timedOut "timeout does not consume anything"
                    use cancel = new CancellationTokenSource()
                    let cancelled = tree.Wait(None, WaitMode.Any, None, cancel.Token)
                    cancel.Cancel()

                    do!
                        TestSupport.throwsTask<OperationCanceledException>
                            (fun () -> task { let! _ = cancelled.WaitAsync timeout in return () })
                            "cancelled waiter"

                    let pending = Array.init 32 (fun _ -> wait tree WaitMode.Any)
                    let subset = List.take 16 names
                    let filtered = tree.Wait(Some subset, WaitMode.All, None, ct)
                    release.SetResult()
                    let! first = Task.WhenAll pending
                    let! selected = filtered.WaitAsync timeout
                    let observed = Collections.Generic.HashSet<string>()

                    let collect (name, outcome) =
                        Expect.equal outcome (Outcome.Finished name) name
                        Expect.isTrue (observed.Add name) "unique observation"

                    Array.iter (List.exactlyOne >> collect) first

                    for name, outcome in selected do
                        Expect.contains subset name "filter respected"
                        collect (name, outcome)

                    for _ in observed.Count + 1 .. names.Length do
                        let! result = wait tree WaitMode.Any
                        collect (List.exactlyOne result)

                    Expect.isTrue (observed.SetEquals names) "all observed"
                    let empty = tree.Wait(None, WaitMode.Any, None, ct)
                    Expect.isTrue empty.IsCompletedSuccessfully "empty tree returns synchronously"
                    let! last = empty
                    Expect.isEmpty last "no stale signal or result"
                }

            testCaseTask "unobserved runs apply backpressure and release capacity one result at a time"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let mutable generation = 0
                    // Close steering synchronously so each Send must join and start a new generation.
                    let register _ (child: ChildControl) = child.CloseAndDrain() |> ignore

                    let run _ (_: ChildControl) _ =
                        generation <- generation + 1
                        Task.FromResult(Outcome.Finished(string generation))

                    use tree =
                        new AgentTree(tmp.Root, env, session tmp, 0, [], run, register, ignore, ct)

                    let! spawned = tree.Spawn(spawn "worker")
                    Expect.isOk spawned "first run"

                    for _ in 2 .. Agents.maxUnobservedRuns do
                        let! sent = tree.Send("worker", "resume")
                        ok sent

                    let! refused = tree.Send("worker", "overflow")
                    Expect.isError refused "cannot overwrite an outstanding result"
                    let! extra = tree.Spawn(spawn "extra")
                    Expect.isError extra "spawns share the same bound"
                    let! first = wait tree WaitMode.Any
                    Expect.equal first [ "worker", Outcome.Finished "1" ] "oldest retained"
                    let! resumed = tree.Send("worker", "resume")
                    ok resumed
                    let! rest = wait tree WaitMode.All
                    Expect.equal rest.Length Agents.maxUnobservedRuns "no results lost"

                    rest
                    |> List.iteri (fun i result ->
                        Expect.equal result ("worker", Outcome.Finished(string (i + 2))) "generation order")
                }

            testCaseTask "filtered waits unlink completions and a stopped tree releases pending Any waiters"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let run (child: SessionMeta) _ (token: CancellationToken) =
                        task {
                            if child.title = "blocked" then
                                do! Task.Delay(Timeout.Infinite, token)

                            return Outcome.Finished child.title
                        }

                    use tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, ct)

                    for name in [ "one"; "two"; "three"; "blocked" ] do
                        let! spawned = tree.Spawn(spawn name)
                        Expect.isOk spawned name

                    let! one = tree.Wait(Some [ "one" ], WaitMode.Any, None, ct).WaitAsync timeout
                    Expect.equal one [ "one", Outcome.Finished "one" ] "filtered Any"

                    let! both =
                        tree.Wait(Some [ "one"; "two"; "three" ], WaitMode.All, None, ct).WaitAsync timeout

                    Expect.equal (both |> List.map fst |> List.sort) [ "three"; "two" ] "remaining subset"
                    let pending = Array.init 8 (fun _ -> wait tree WaitMode.Any)
                    Expect.isTrue (pending |> Array.forall (fun t -> not t.IsCompleted)) "only blocked is left"
                    do! tree.StopAndDisposeControlsAsync().WaitAsync timeout
                    let! answers = Task.WhenAll pending
                    let delivered = Array.toList answers |> List.concat

                    Expect.isTrue
                        (List.isEmpty delivered || delivered = [ "blocked", Outcome.Cancelled ])
                        "at most once"

                    let! empty = wait tree WaitMode.Any
                    Expect.isEmpty empty "disposed tree drained"
                }

            testCaseTask "Any observes once, timeouts retain pending runs and All joins both"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    let slow = signal<unit>()

                    let run (child: SessionMeta) _ token =
                        task {
                            if child.title = "slow" then
                                do! slow.Task.WaitAsync(token: CancellationToken)

                            return Outcome.Finished child.title
                        }

                    use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)

                    for name in [ "fast"; "slow" ] do
                        let! result = tree.Spawn(spawn name)
                        ignore (ok result)

                    let! first = wait tree WaitMode.Any
                    Expect.equal first [ "fast", Outcome.Finished "fast" ] "first"
                    let! none = tree.Wait(None, WaitMode.Any, Some 20, ct)
                    Expect.isEmpty none "no duplicate"
                    let second = wait tree WaitMode.Any
                    Expect.isFalse second.IsCompleted "blocks on slow"
                    slow.SetResult()
                    let! doneSlow = second
                    Expect.equal doneSlow [ "slow", Outcome.Finished "slow" ] "second"

                    for name in [ "fast"; "slow" ] do
                        let! resumed = tree.Send(name, "again")
                        ignore (ok resumed)

                    let! both = wait tree WaitMode.All
                    Expect.equal (List.map fst both |> List.sort) [ "fast"; "slow" ] "all"
                    let! none = wait tree WaitMode.All
                    Expect.isEmpty none "fully observed"
                }

            testCaseTask "resuming many children preserves every unobserved completion"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let release = signal<unit>()

                    let run _ (drain: DrainMode -> string list) (token: CancellationToken) =
                        task {
                            let input = drain DrainMode.Continue |> List.exactlyOne

                            if input = "[from parent]: again" then
                                do! release.Task.WaitAsync token

                            return Outcome.Finished input
                        }

                    use tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, ct)
                    let names = [ for i in 1..80 -> $"child-{i}" ]

                    for name in names do
                        let! result = tree.Spawn(spawn name)
                        ignore (ok result)

                    do! TestSupport.waitUntil timeout (fun _ -> Task.FromResult(tree.Active().IsEmpty)) "first run"

                    for name in names do
                        let! sent = tree.Send(name, "again")
                        ok sent

                    Expect.equal (tree.Active().Length) names.Length "all resumed"
                    release.SetResult()
                    let! results = wait tree WaitMode.All
                    let byName = results |> List.groupBy fst |> Map.ofList

                    for name in names do
                        Expect.equal
                            (List.map snd byName[name])
                            [ Outcome.Finished name; Outcome.Finished "[from parent]: again" ]
                            name
                }

            testCaseTask "an idle wake before observation returns both completions"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp

                    let run _ (drain: DrainMode -> string list) _ =
                        Task.FromResult(Outcome.Finished(String.concat "," (drain DrainMode.Continue)))

                    use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)
                    let! child = tree.Spawn(spawn "one")
                    ignore (ok child)
                    use deadline = new CancellationTokenSource(timeout)

                    while not (tree.Active().IsEmpty) do
                        do! Task.Delay(1, deadline.Token)

                    let! sent = tree.Send("one", "again")
                    ignore (ok sent)
                    let! both = wait tree WaitMode.All

                    Expect.equal
                        both
                        [
                            "one", Outcome.Finished "one"
                            "one", Outcome.Finished "[from parent]: again"
                        ]
                        "no lost completion"
                }

            testCaseTask "prepared spawns pin template restrictions and refuse a retargeted cwd or stopped parent"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let parent = session tmp
                    let alias = tmp.Path "repo/alias"
                    Directory.CreateSymbolicLink(alias, tmp.Dir "first") |> ignore

                    let template =
                        Catalog.parseFrontmatter
                            CatalogKind.Agent
                            false
                            "reader"
                            "/agents/reader.md"
                            "---\nreadonly: true\nmodel: small\nworktree: true\n---\nread"
                        |> ok

                    use tree =
                        new AgentTree(
                            tmp.Root,
                            env,
                            parent,
                            0,
                            [ template ],
                            (fun _ _ _ -> failtest "unexpected launch"),
                            ct
                        )

                    let req =
                        { spawn "copy" with
                            cwd = Some alias
                            template = Some "reader"
                        }

                    let prepared = tree.PrepareSpawn req |> ok
                    Expect.equal prepared.cwd (Some(tmp.Path "first")) "resolved"
                    Expect.equal prepared.autonomy (Some parent.autonomy) "attenuated"
                    Expect.equal prepared.model (Some "small") "template model"
                    Expect.isTrue (prepared.worktree && prepared.readOnly) "template constraints"
                    Directory.Delete alias
                    Directory.CreateSymbolicLink(alias, tmp.Dir "second") |> ignore
                    let! changed = tree.SpawnPrepared(alias, prepared)
                    Expect.equal changed (Error "Spawn constraints changed during review.") "alias changed"
                    let current = tree.PrepareSpawn req |> ok
                    do! tree.StopAsync()
                    let! stopped = tree.SpawnPrepared(alias, current)
                    Expect.equal stopped (Error "Parent stopped.") "recheck at execution"
                }

            testCaseTask "fork redacts private calls in mixed batches and omits the active spawn"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    use w = SessionWriter.OpenExisting(tmp.Root, m.id) |> ok |> fst

                    let call id name =
                        TurnBlock.Call { id = id; name = name; args = "{}" }

                    let native id name =
                        let scope =
                            {
                                provider = "openai"
                                model = "m"
                                accountDigest = "a"
                                prefixDigest = None
                            }

                        let payload =
                            sprintf """{"type":"function_call","call_id":"%s","name":"%s","arguments":"{}"}""" id name

                        TurnBlock.Content(ContentBlock.Opaque(scope, payload))

                    let text = TurnBlock.Content(ContentBlock.Text "visible")

                    let turn calls =
                        Event.ModelTurn(TurnContent.ToolCalls calls, None)

                    let result id =
                        Event.ToolResult
                            {
                                callId = id
                                output = Fixtures.output id
                            }

                    for event in
                        [
                            Event.Input(User, "earlier", [])
                            turn
                                [
                                    text
                                    native "private" "memory"
                                    call "private" "memory"
                                    native "kept" "read"
                                    call "kept" "read"
                                    call "prompt" "ask_user"
                                ]
                            result "private"
                            result "kept"
                            result "prompt"
                            turn [ call "active" "agent" ]
                        ] do
                        let! _ = w.Append event
                        ()

                    let template =
                        Catalog.parseFrontmatter
                            CatalogKind.Agent
                            false
                            "reader"
                            "/agents/reader.md"
                            "---\nreadonly: true\n---\nread only"
                        |> ok

                    let run _ (drain: DrainMode -> string list) _ =
                        Task.FromResult(Outcome.Finished(drain DrainMode.Continue |> List.head))

                    use tree = new AgentTree(tmp.Root, env, m, 0, [ template ], run, ct)

                    let! created =
                        tree.Spawn
                            { spawn "copy" with
                                context = SpawnContext.Fork
                                template = Some "reader"
                            }

                    let child = ok created
                    Expect.isTrue child.readOnly "template restriction"
                    let! _ = wait tree WaitMode.All
                    let entries = Journal.readEntries (tmp.Path("sessions/" + child.id)) |> ok
                    Expect.equal entries.Length 5 "settled prefix"
                    Expect.equal (History.repair entries) [] "paired"

                    Expect.equal
                        entries[3].event
                        (turn [ text; call "kept" "read" ])
                        "visible text and shared call only"

                    Expect.equal entries[4].event (result "kept") "only shared output"
                }

            testCaseTask "direct worktree creation and cleanup agree on a linked home"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! initRepo repo
                    let home = tmp.Dir "private"
                    let alias = Directory.CreateSymbolicLink(tmp.Path "alias", home)
                    let! created = Agents.createWorktree alias.FullName repo "worker" None env ct
                    let tree = ok created
                    Expect.equal (Path.GetDirectoryName tree.path) (Path.Combine(home, "worktrees")) "real home"
                    let! removed = Agents.cleanup alias.FullName tree env
                    ignore (ok removed)
                    Expect.isFalse (Directory.Exists tree.path) "managed path recognized"
                }

            testCaseTask "nested worktrees use the spawning HEAD and survive removal of the parent checkout"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = session tmp
                    do! initRepo root.cwd

                    let run _ _ _ =
                        Task.FromResult(Outcome.Finished "done")

                    let checkout (agents: AgentTree) name =
                        task {
                            let! child = agents.Spawn { spawn name with worktree = true }
                            let! _ = wait agents WaitMode.All
                            return ok child
                        }

                    use parents = new AgentTree(tmp.Root, env, root, 0, [], run, ct)
                    let! parent = checkout parents "parent"
                    do! importRevision root.cwd "main" "from refs/heads/main^0\n"
                    use children = new AgentTree(tmp.Root, env, parent, 1, [], run, ct)
                    let! child = checkout children "child"
                    let tree = child.worktree.Value
                    Expect.equal tree.baseRepo root.cwd "stable main checkout"
                    Expect.equal tree.baseCommit parent.worktree.Value.baseCommit "parent HEAD after main advanced"

                    let dirty = Path.Combine(child.cwd, "work")
                    File.WriteAllText(dirty, "keep")
                    let! removed = parents.Kill "parent"
                    ok removed
                    Expect.isFalse (Directory.Exists parent.cwd) "clean parent removed"
                    let! kept = children.Kill "child"
                    ok kept
                    Expect.equal (File.ReadAllText dirty) "keep" "dirty child retained"
                    let! sent = children.Send("child", "continue")
                    ok sent
                    let! _ = wait children WaitMode.All

                    File.Delete dirty
                    let! legacy = Agents.cleanup tmp.Root { tree with baseRepo = parent.cwd } env
                    Expect.isError legacy "missing base repository"
                    Expect.isTrue (Directory.Exists child.cwd) "no fallback removal"
                    let! removed = Agents.cleanup tmp.Root tree env
                    ok removed
                    Expect.isFalse (Directory.Exists child.cwd) "removed via recorded repository"
                    let! resumed = children.Send("child", "resume")
                    ok resumed
                    let! _ = wait children WaitMode.All
                    Expect.isTrue (Directory.Exists child.cwd) "checkout recreated from main"
                    let! cleaned = children.Kill "child"
                    ok cleaned
                    Expect.isFalse (Directory.Exists child.cwd) "clean child removed"
                }

            testCaseTask "a failed worktree listing only permits fallback to a stable checkout"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! initRepo repo

                    let git =
                        tmp.Write
                            "bin/git"
                            """#!/bin/sh
PATH=${PATH#*:}
case " $* " in *" worktree list "*) exit 1 ;; esac
exec git "$@"
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let host = env.Add("PATH", tmp.Path "bin" + ":" + env["PATH"])
                    let! created = Agents.createWorktree tmp.Root repo "parent" None host ct
                    let parent = ok created
                    Expect.equal parent.baseRepo repo "original checkout is a usable fallback"
                    let! nested = Agents.createWorktree tmp.Root parent.path "child" None host ct
                    Expect.isError nested "temporary parent cannot serve as baseRepo"

                    Expect.equal
                        (Directory.GetDirectories(tmp.Path "worktrees"))
                        [| parent.path |]
                        "no partial checkout"
                }

            testCaseTask "kill and disposal skip busy children and checkouts no longer owned by the child"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    do! initRepo m.cwd

                    let run _ _ _ =
                        Task.FromResult(Outcome.Finished "done")

                    use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)

                    let checkout name =
                        task {
                            let! child = tree.Spawn { spawn name with worktree = true }
                            let! _ = wait tree WaitMode.All
                            return ok child
                        }

                    let! busy = checkout "busy"
                    let! changed = checkout "changed"
                    use _held = SessionWriter.OpenExisting(tmp.Root, busy.id) |> ok |> fst

                    do
                        use writer = SessionWriter.OpenExisting(tmp.Root, changed.id) |> ok |> fst
                        writer.WriteMeta { changed with worktree = None }

                    for child in [ busy; changed ] do
                        let! killed = tree.Kill child.childName.Value
                        ok killed
                        Expect.isTrue (Directory.Exists child.cwd) "kill preserved checkout"

                    do! (tree :> IAsyncDisposable).DisposeAsync()

                    for child in [ busy; changed ] do
                        Expect.isTrue (Directory.Exists child.cwd) "disposal preserved checkout"
                }

            testCaseTask "real commits survive send, idle close and restart. Clean worktrees are reaped"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    do! initRepo m.cwd
                    File.AppendAllText(Path.Combine(m.cwd, ".git/info/exclude"), "\nignored\n")

                    let run (child: SessionMeta) drain _ =
                        task {
                            match drain DrainMode.Continue with
                            | [ "commit" ] ->
                                let git = GitFixture.run child.cwd
                                git [ "status"; "--porcelain" ]
                                File.WriteAllText(Path.Combine(child.cwd, "source"), "changed")
                                git [ "add"; "source" ]
                                let branch = child.worktree.Value.branch

                                do!
                                    importRevision
                                        child.cwd
                                        branch
                                        $"from refs/heads/{branch}^0\nM 100644 inline source\ndata 7\nchanged\n"

                                git [ "diff"; "--cached"; "--exit-code" ]
                            | [ "ignored" ] -> File.WriteAllText(Path.Combine(child.cwd, "ignored"), "local")
                            | [ "dirty" ] -> File.WriteAllText(Path.Combine(child.cwd, "new"), "work")
                            | _ -> ()

                            return Outcome.Finished child.cwd
                        }

                    let paths = Collections.Generic.Dictionary<string, string>()

                    do!
                        task {
                            use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)

                            for name in [ "clean"; "commit"; "dirty"; "ignored"; "close" ] do
                                let! spawned = tree.Spawn { spawn name with worktree = true }
                                let child = ok spawned
                                paths[name] <- child.cwd
                                let! doneRun = wait tree WaitMode.All
                                Expect.equal doneRun [ name, Outcome.Finished child.cwd ] "native checkout"
                                let! sent = tree.Send(name, "again")
                                ignore (ok sent)
                                let! again = wait tree WaitMode.All
                                Expect.equal again doneRun "worktree reused"

                                if name <> "close" then
                                    let! killed = tree.Kill name
                                    ignore (ok killed)
                                    Expect.equal (Directory.Exists child.cwd) (name <> "clean") "clean only"
                        }

                    Expect.isFalse (Directory.Exists paths["close"]) "close reaps clean"
                    use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)

                    let! resumed = tree.Send("close", "restart")
                    ignore (ok resumed)
                    let! reopened = wait tree WaitMode.All
                    Expect.equal reopened [ "close", Outcome.Finished paths["close"] ] "recreated clean checkout"
                    Expect.isTrue (Directory.Exists paths["close"]) "same checkout"

                    for name in [ "commit"; "dirty"; "ignored" ] do
                        Expect.isTrue (Directory.Exists paths[name]) "work preserved"
                        let! killed = tree.Kill name
                        ok killed
                        Expect.isTrue (Directory.Exists paths[name]) "kill after restart preserves work"
                }
        ]
