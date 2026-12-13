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

    use writer = SessionWriter.Open(tmp.Root, m.id) |> ok
    writer.WriteMeta m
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
                    let! killed = root.Kill("agent_1", false).WaitAsync timeout
                    ignore (ok killed)
                    Expect.isTrue stopped.Task.IsCompleted "helper joined"
                    Expect.isEmpty (root.Active()) "worker joined"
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
                            use writer = SessionWriter.Open(tmp.Root, child.id) |> ok
                            let! _ = writer.Append(Event.Input(Notice, "open", []))
                            let inputs = drain ()

                            for text in inputs do
                                seen.Enqueue text

                            if inputs = [ "one" ] then
                                ready.SetResult()
                                do! release.Task

                                for text in drain () do
                                    seen.Enqueue text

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
                            use _idle = SessionWriter.Open(tmp.Root, id) |> ok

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

            testCaseTask "board delivery keeps the same child registered across consecutive exit drains"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let mutable children = Map.empty
                    let events = ResizeArray<string>()

                    let register (m: SessionMeta) control =
                        events.Add "register"
                        children <- Map.add m.id control children

                    let remove id =
                        events.Add "remove"
                        children <- Map.remove id children

                    let run (m: SessionMeta) drain _ =
                        let text = drain () |> List.exactlyOne
                        events.Add text

                        // Arrive after the run's last drain, forcing AgentTree to re-enter.
                        if text <> "second" then
                            let next = if text = "worker" then "first" else "second"
                            let push = Map.find m.id children
                            Expect.isTrue (push (ChildCommand.Board next)) "targeted delivery accepted"

                        Task.FromResult(Outcome.Finished text)

                    use tree =
                        new AgentTree(tmp.Root, env, session tmp, 0, [], run, register, remove, ct)

                    let! spawned = tree.Spawn(spawn "worker")
                    Expect.isOk spawned "spawn"
                    let! completed = wait tree WaitMode.All
                    Expect.equal completed [ "worker", Outcome.Finished "second" ] "one run"

                    Expect.equal
                        (List.ofSeq events)
                        [ "register"; "worker"; "first"; "second"; "remove" ]
                        "no offline gap"

                    Expect.isEmpty children "unregistered on exit"
                }

            testCaseTask "killing a child with 64 unread messages still permits a new turn"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let ready = signal<unit>()

                    let run _ (drain: unit -> string list) token =
                        task {
                            let input = drain () |> List.exactlyOne

                            if input = "worker" then
                                ready.SetResult()
                                do! Task.Delay(Timeout.Infinite, token)

                            return Outcome.Finished input
                        }

                    use tree = new AgentTree(tmp.Root, env, session tmp, 0, [], run, ct)
                    let! child = tree.Spawn(spawn "worker")
                    ignore (ok child)
                    do! ready.Task.WaitAsync timeout

                    for _ in 1..64 do
                        let! sent = tree.Send("worker", "pending")
                        ignore (ok sent)

                    let! full = tree.Send("worker", "overflow")
                    Expect.isError full "live queue full"
                    let! killed = tree.Kill("worker", false)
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

            testCaseTask "an idle wake before observation returns both completions"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp

                    let run _ (drain: unit -> string list) _ =
                        Task.FromResult(Outcome.Finished(String.concat "," (drain ())))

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

            testCaseTask "fork redacts private calls in mixed batches and omits the active spawn"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    use w = SessionWriter.Open(tmp.Root, m.id) |> ok

                    let call id name =
                        TurnBlock.Call { id = id; name = name; args = "{}" }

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
                            turn [ call "private" "memory"; call "kept" "read"; call "prompt" "ask_user" ]
                            result "private"
                            result "kept"
                            result "prompt"
                            turn [ call "active" "agent" ]
                        ] do
                        let! _ = w.Append event
                        ()

                    let template =
                        Catalog.parseFrontmatter CatalogKind.Agent false "reader" "---\nreadonly: true\n---\nread only"
                        |> ok

                    let run _ (drain: unit -> string list) _ =
                        Task.FromResult(Outcome.Finished(drain () |> List.head))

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
                    Expect.equal entries[3].event (turn [ call "kept" "read" ]) "only shared call"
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
                    let! removed = Agents.cleanup alias.FullName tree env false
                    ignore (ok removed)
                    Expect.isFalse (Directory.Exists tree.path) "managed path recognized"
                }

            testCaseTask "real commits survive send, idle close and restart. Clean worktrees are reaped"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let m = session tmp
                    do! initRepo m.cwd

                    let run (child: SessionMeta) drain _ =
                        task {
                            match drain () with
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
                            | [ "dirty" ] -> File.WriteAllText(Path.Combine(child.cwd, "new"), "work")
                            | _ -> ()

                            return Outcome.Finished child.cwd
                        }

                    let paths = Collections.Generic.Dictionary<string, string>()

                    do!
                        task {
                            use tree = new AgentTree(tmp.Root, env, m, 0, [], run, ct)

                            for name in [ "clean"; "commit"; "dirty"; "close" ] do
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
                                    let! killed = tree.Kill(name, false)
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

                    for name in [ "commit"; "dirty" ] do
                        Expect.isTrue (Directory.Exists paths[name]) "work preserved"
                        let! removed = tree.Kill(name, true)
                        ignore (ok removed)
                        Expect.isFalse (Directory.Exists paths[name]) "explicit cleanup"
                }
        ]
