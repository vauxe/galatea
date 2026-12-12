module internal Galatea.Agent.HostUnifiedTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

module J = JsonOutput

let unifiedHostTests =
    [
        testCaseTask "Group input, task settlements and system notices stay outside Auto classifier context"
        <| fun () ->
            task {
                let observed = ConcurrentQueue<string list>()

                use f =
                    fixture (fun config ->
                        { config with
                            classifier =
                                Some(fun request _ ->
                                    observed.Enqueue request.userMessages
                                    Task.FromResult(Ok(Verdict.Allow, Usage.zero)))
                        })

                let s = createdIn f (settings PermissionMode.Default)
                let group = GroupId "trusted-boundary-test"

                for source, text in
                    [
                        Source.System "notice", "system"
                        Source.Peer(PeerOrigin.Session(SessionId "child")), "child"
                        Source.Task(TaskId "background"), "result"
                        Source.User, "direct request"
                    ] do
                    f.store.Append(s.id, MessageBody.Input(source, [ Part.Text text ]), DateTimeOffset.UtcNow)
                    |> ignore

                f.model.Reply(fun _ -> turn "tool" [ call "one" "run" "{}" ])
                f.model.Reply(fun _ -> turn "finished" [])

                f.host.CreateGroup(
                    group,
                    "Team",
                    [ GroupMemberEdit.Add(GroupMemberSession.Existing s.id, "agent", false) ]
                )
                |> Result.defaultWith failtest
                |> ignore

                f.host.PostGroupMessage(group, "group request", GroupDispatch.All)
                |> Result.defaultWith failtest
                |> ignore

                do! settle f

                let receipt =
                    f.store.Log s.id
                    |> List.find (fun m ->
                        match m.message.body with
                        | MessageBody.Input(Source.Peer(PeerOrigin.Group g), _) -> g = group
                        | _ -> false)

                Expect.equal
                    (List.ofSeq observed)
                    [ [ "direct request" ] ]
                    "only direct human requests reach the classifier"

                Expect.isTrue (isAttached f.store s.id receipt.message.id) "peer receipt attached"

                f.CloseStore()
                use reopened = Store.Open f.directory
                use recovered = HostTestSupport.recoverHost (reopened, f.config)
                Expect.isTrue (isAttached reopened s.id receipt.message.id) "Peer receipt survives restart"
                Expect.isFalse (recovered.Busy()) "startup does not reschedule the attached Peer input"
            }

        testCaseTask "adapter facts persist with a failed task and reach the terminal TaskChanged event"
        <| fun () ->
            task {
                let facts = TaskFacts.Shell(Some 17, false)

                let adapter =
                    { tool "probe" ToolEffect.ReadOnly within (fun _ _ -> failtest "unused") with
                        run =
                            fun _ _ _ ->
                                Task.FromResult
                                    {
                                        outcome = Outcome.Failed "exit 17"
                                        facts = Some facts
                                    }
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ adapter ]
                        })

                let parent = createdIn f askSettings
                f.model.Reply(fun _ -> turn "shell" [ call "a" "probe" "{}" ])
                f.model.Reply(fun _ -> turn "finished" [])
                send f parent.id "check"
                do! settle f
                f.CloseStore()
                use reopened = Store.Open f.directory
                let row = reopened.Tasks parent.id |> List.exactlyOne
                Expect.equal row.facts (Some facts) "typed facts survive reopening"
                Expect.equal row.state (TaskState.Done(Outcome.Failed "exit 17")) "terminal failure persisted"

                Expect.isTrue
                    (f.events |> Seq.contains (Event.TaskChanged row))
                    "the terminal event has the same complete record"

                let json =
                    reopened.QueryHistory(
                        parent,
                        "SELECT facts->>'kind',facts->>'exitCode',facts->>'timedOut' FROM tasks",
                        2000,
                        CancellationToken.None
                    )
                    |> Result.defaultWith failtest

                Expect.stringContains json """["shell",17,0]""" "facts are queryable by field"
            }

        testCaseTask "worktree spawn freezes resolved settings and keeps the writer active until close"
        <| fun () ->
            task {
                let calls = ConcurrentQueue<string>()

                use f =
                    fixtureWithStore (fun store config ->
                        { config with
                            resolveSpawn =
                                fun request ->
                                    Ok
                                        { request.parent with
                                            providerProfile = request.provider
                                            model = defaultArg request.model request.parent.model
                                            profile = request.profile
                                            rawPrompt = true
                                            mode = PermissionMode.Bypass
                                            escalation = EscalationPolicy.Auto
                                        }
                            worktrees.acquire =
                                fun (SessionId id) repo lease _ ->
                                    let wt: WorktreeRef =
                                        {
                                            id = id
                                            repoRoot = repo
                                            path = Path.Combine(store.Directory, "managed")
                                            baseCommit = "abc"
                                        }

                                    let now = config.clock ()

                                    lease.Register(wt, now)
                                    |> Result.bind (fun () ->
                                        Directory.CreateDirectory wt.path |> ignore
                                        File.WriteAllText(Path.Combine(wt.path, "change"), "persist")
                                        store.ActivateWorktree(wt.id, now))
                                    |> Result.map (fun () -> wt)
                                    |> Task.FromResult
                            worktrees.seal =
                                fun wt _ ->
                                    calls.Enqueue("seal " + wt.id)

                                    Task.FromResult(
                                        Ok
                                            {
                                                diffSummary = Some "1 file changed"
                                                clean = false
                                            }
                                    )
                            worktrees.reclaim =
                                fun wt _ ->
                                    calls.Enqueue("reclaim " + wt.id)
                                    Directory.Delete(wt.path, true)
                                    Task.FromResult(Ok())
                        })

                let parent = createdIn f askSettings

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call
                                "spawn"
                                "agent_spawn"
                                """{"prompt":"write","context":"fork","workspace":"worktree","provider":"second","model":"small","profile":"worker","tools":["probe","not_selected"]}"""
                        ])

                for _ in 1..4 do
                    f.model.Reply(fun _ -> turn "done" [])

                send f parent.id "delegate"
                do! settle f
                let child = f.store.DirectChildren parent.id |> List.exactlyOne
                let wt = Workspace.worktreeRef child.settings.workspace |> Option.get

                Expect.equal
                    (child.settings.model,
                     child.settings.providerProfile,
                     child.settings.profile,
                     child.settings.rawPrompt)
                    ("small", Some "second", Some "worker", true)
                    "resolver output frozen"

                Expect.equal
                    (child.settings.mode, child.settings.escalation, child.settings.tools)
                    (PermissionMode.Default, EscalationPolicy.Ask, Set.singleton "probe")
                    "resolver cannot relax mode, policy or tools"

                let record = f.store.Tasks parent.id |> List.exactlyOne

                Expect.isNone record.facts "spawn has no task-specific facts"

                let (TaskId input) = record.id

                let receipt =
                    J.objectText
                        [
                            "input_id", J.text input
                            "auto_close", J.boolean false
                            "base_commit", J.text "abc"
                            "session_id", J.text (sessionText child.id)
                            "worktree_id", J.text wt.id
                        ]

                Expect.equal
                    record.state
                    (TaskState.Done(Outcome.Returned [ Part.Text receipt ]))
                    "inline spawn receipt"

                Expect.contains
                    (f.Bodies parent.id)
                    (MessageBody.Input(Source.Peer(PeerOrigin.Session child.id), [ Part.Text "done" ]))
                    "first turn reports to the parent"

                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Active "open writer remains active"
                let! rewound = f.host.Rewind(parent.id, None)
                Expect.isOk rewound "abandon spawn"
                do! settle f
                Expect.isTrue (f.store.Session child.id).Value.closed "rewind closes the abandoned child"
                f.host.Close parent.id
                do! settle f
                Expect.equal (List.ofSeq calls) [ "seal " + wt.id ] "close and rewind retain a sealed tree"
                Expect.isTrue (File.Exists(Path.Combine(wt.path, "change"))) "dirty file is preserved"
                let! deleted = f.host.Delete(parent.id, false)
                Expect.isOk deleted "explicit delete succeeds"
                Expect.equal (List.ofSeq calls) [ "seal " + wt.id; "reclaim " + wt.id ] "explicit delete reclaims once"
                Expect.isFalse (Directory.Exists wt.path) "simulated Git cleanup removed the directory"
                Expect.isNone (f.store.GetWorktree wt.id) "registration removed"
            }

        testCaseTask "readonly_worktree accepts active and sealed trees and rejects creating and reclaiming trees"
        <| fun () ->
            task {
                use f = fixture id
                let parent = createdIn f (settings PermissionMode.Bypass)
                let now = f.config.clock ()

                let wt: WorktreeRef =
                    {
                        id = "review"
                        path = "/review"
                        repoRoot = "/repo"
                        baseCommit = "abc"
                    }

                Expect.isOk (f.store.RegisterWorktree(wt, None, now)) "register creating"

                let attempt expected =
                    task {
                        let before = (f.store.DirectChildren parent.id).Length

                        f.model.Reply(fun _ ->
                            turn
                                ""
                                [
                                    call
                                        "spawn"
                                        "agent_spawn"
                                        """{"prompt":"inspect","workspace":"readonly_worktree","worktree_id":"review"}"""
                                ])

                        let replies = if expected then 2 else 1

                        for _ in 1..replies do
                            f.model.Reply(fun _ -> turn "done" [])

                        send f parent.id "review"
                        do! settle f
                        let children = f.store.DirectChildren parent.id
                        Expect.equal children.Length (before + (if expected then 1 else 0)) "mount admission"

                        for child in
                            children
                            |> List.filter (fun c ->
                                c.settings.workspace <> Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)) do
                            Expect.isTrue (child.autoClose && child.closed) "blind reviewers close after their report"

                            Expect.equal
                                child.settings.workspace
                                (Workspace.Worktree(wt, WorkspaceAccess.ReadOnly))
                                "read-only mount"
                    }

                do! attempt false
                Expect.isOk (f.store.ActivateWorktree(wt.id, now)) "activate"
                do! attempt false
                let origin = f.store.Append(parent.id, MessageBody.Notice "writer assignment", now)

                f.store.CreateSession(
                    { parent.settings with
                        workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                    },
                    SessionLineage.Child(parent.id, origin.message.id),
                    None,
                    now
                )
                |> Result.defaultWith failtest
                |> ignore

                do! attempt true
                Expect.isOk (f.store.SealWorktree(wt.id, None, now)) "seal"
                do! attempt true

                for child in f.store.DirectChildren parent.id do
                    f.host.Close child.id

                do! settle f
                Expect.isOk (f.store.BeginWorktreeReclaim(wt.id, now)) "reclaim pending"
                do! attempt false
            }

        testCaseTask "Close and Rewind seal after a writer stops and failed reclamation can be retried"
        <| fun () ->
            task {
                for rewind in [ false; true ] do
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let stopped =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let seals = ConcurrentQueue<string>()
                    let mutable attempts = 0
                    let mutable reentrantReclaim = ignore

                    let writer =
                        tool "writer" ToolEffect.IsolatedWrite TimeSpan.Zero (fun _ token ->
                            task {
                                use _cancel =
                                    token.Register(fun () ->
                                        reentrantReclaim ()
                                        stopped.TrySetResult() |> ignore)

                                entered.SetResult()
                                do! release.Task
                                return Outcome.Returned [ Part.Text "last write" ]
                            })

                    use f =
                        fixture (fun c ->
                            { c with
                                toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                                worktrees.seal =
                                    fun wt _ ->
                                        seals.Enqueue wt.id

                                        Task.FromResult(
                                            Ok
                                                {
                                                    diffSummary = Some "captured"
                                                    clean = false
                                                }
                                        )
                                worktrees.reclaim =
                                    fun _ _ ->
                                        attempts <- attempts + 1
                                        Task.FromResult(if attempts = 1 then Error "busy mount" else Ok())
                            })

                    let wt: WorktreeRef =
                        {
                            id = "tree"
                            repoRoot = "/repo"
                            path = Path.Combine(f.directory, "tree")
                            baseCommit = "abc"
                        }

                    let now = f.config.clock ()
                    Expect.isOk (f.store.RegisterWorktree(wt, None, now)) "register"
                    Expect.isOk (f.store.ActivateWorktree(wt.id, now)) "activate"

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Bypass with
                                workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                                tools = Set.singleton "writer"
                            }

                    Expect.equal
                        (f.store.GetWorktree wt.id).Value.ownerSession
                        (Some s.id)
                        "owner claimed in Session transaction"

                    let mutable reclaimResult = None

                    reentrantReclaim <-
                        fun () ->
                            reclaimResult <-
                                Some(f.host.ReclaimWorktree(wt.id, CancellationToken.None).GetAwaiter().GetResult())

                    f.model.Reply(fun _ -> turn "" [ call "write" "writer" "{}" ])
                    f.model.Reply(fun _ -> turn "wait" [])
                    send f s.id "start"

                    try
                        do! entered.Task.WaitAsync within
                        do! eventually (fun () -> not (f.host.IsStepping s.id)) "parent step ended"

                        if rewind then
                            let! rewound = f.host.Rewind(s.id, None)
                            Expect.isOk rewound "rewind while background writer runs"
                        else
                            f.host.Close s.id

                        do! stopped.Task.WaitAsync within

                        Expect.equal
                            reclaimResult
                            (Some(
                                Error(
                                    if rewind then
                                        "Cannot reclaim an active worktree. Close its Session first."
                                    else
                                        "The worktree is busy."
                                )
                            ))
                            "open writer or pending seal blocks reentrant reclaim"

                        Expect.isEmpty seals "writer must exit before capturing diff"
                        // Snapshot exactly the committed crash window, without letting the old worker finish.
                        let copy = Directory.CreateDirectory(Path.Combine(f.directory, "restart")).FullName

                        do
                            use source =
                                new SqliteConnection(
                                    "Data Source=" + Path.Combine(f.directory, "galatea.sqlite") + ";Pooling=False"
                                )

                            use target =
                                new SqliteConnection(
                                    "Data Source=" + Path.Combine(copy, "galatea.sqlite") + ";Pooling=False"
                                )

                            source.Open()
                            target.Open()
                            source.BackupDatabase target

                        use reopened = Store.Open copy
                        use restarted = HostTestSupport.recoverHost (reopened, f.config)
                        let row = (reopened.GetWorktree wt.id).Value

                        Expect.equal
                            (row.state, row.diffSummary)
                            ((if rewind then
                                  WorktreeState.Active
                              else
                                  WorktreeState.Sealed),
                             None)
                            "durable before capture"

                        Expect.equal
                            (HostWorktrees(reopened, f.config, SessionCoordinator(ignore)).CanWrite wt)
                            rewind
                            "only the open writer survives restart"

                        let available = restarted.SessionAdapters((reopened.Session s.id).Value)

                        Expect.equal
                            (available |> List.exists (fun tool -> tool.spec.name = "writer"))
                            rewind
                            "writer availability after restart"
                    finally
                        release.TrySetResult() |> ignore

                    do! settle f
                    Expect.equal (Seq.toList seals) (if rewind then [] else [ wt.id ]) "seal only closed Sessions"

                    Expect.equal
                        (f.store.GetWorktree wt.id).Value.state
                        (if rewind then
                             WorktreeState.Active
                         else
                             WorktreeState.Sealed)
                        "writer lifecycle"

                    if rewind then
                        f.host.Close s.id

                    do! settle f
                    let! first = f.host.Delete(s.id, false)

                    Expect.equal
                        first
                        (Error(DeleteSessionError.StorageFailure "busy mount"))
                        "reclaim failure reported"

                    Expect.equal
                        (f.store.GetWorktree wt.id).Value.state
                        WorktreeState.ReclaimPending
                        "retry marker remains"

                    Expect.isSome (f.store.Session s.id) "owner remains for retry"
                    let! retry = f.host.Delete(s.id, false)
                    Expect.isOk retry "second explicit delete completes"
                    Expect.isNone (f.store.GetWorktree wt.id) "row removed after successful hook"
            }

        testCaseTask "a blocked seal failure subscriber lets a concurrent Send enter the runtime"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use release = new ManualResetEventSlim()

                use f =
                    fixture (fun cfg ->
                        { cfg with
                            worktrees.seal = fun _ _ -> Task.FromResult(Error "capture failed")
                            publish =
                                fun event ->
                                    cfg.publish event

                                    match event with
                                    | Event.MessageAppended {
                                                                message = { body = MessageBody.Notice text }
                                                            } when text.Contains "capture failed" ->
                                        entered.TrySetResult() |> ignore
                                        release.Wait(within) |> ignore
                                    | _ -> ()
                        })

                let wt =
                    acquireWorktree f.store (SessionId "failed-tree") "/repo" None CancellationToken.None
                    |> _.Result
                    |> Result.defaultWith failtest

                let owner =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        }

                let peer =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            workspace = Workspace.None
                        }

                f.model.Reply(fun _ -> turn "ok" [])
                f.host.Close owner.id

                try
                    do! entered.Task.WaitAsync within

                    let! sent =
                        Task
                            .Run(fun () -> f.host.Send(peer.id, [ Part.Text "concurrent" ]))
                            .WaitAsync(TimeSpan.FromSeconds 3.)

                    Expect.isOk sent "input accepted before the notice callback returns"

                    Expect.isFalse
                        (HostWorktrees(f.store, f.config, SessionCoordinator(ignore)).CanWrite wt)
                        "failed capture remains sealed"
                finally
                    release.Set()

                do! settle f
            }

        testCaseTask "a read-only, workspace-free or Plan parent cannot acquire a writable child"
        <| fun () ->
            task {
                for workspace, mode in
                    [
                        Workspace.None, PermissionMode.Bypass
                        Workspace.Dir("/repo", WorkspaceAccess.ReadOnly), PermissionMode.Default
                        Workspace.Dir("/repo", WorkspaceAccess.ReadWrite), PermissionMode.Plan
                    ] do
                    let calls = ConcurrentQueue<SessionId>()

                    use f =
                        fixture (fun config ->
                            { config with
                                worktrees.acquire =
                                    fun id _ _ _ ->
                                        calls.Enqueue id
                                        Task.FromResult(Error "unexpected acquisition")
                            })

                    let parent =
                        createdIn
                            f
                            { settings mode with
                                workspace = workspace
                            }

                    f.model.Reply(fun _ ->
                        turn "" [ call "spawn" "agent_spawn" """{"prompt":"write","workspace":"worktree"}""" ])

                    for _ in 1..2 do
                        f.model.Reply(fun _ -> turn "done" [])

                    send f parent.id "delegate"
                    do! settle f
                    Expect.isEmpty calls "refusal precedes the external side effect"
                    Expect.isEmpty (f.store.DirectChildren parent.id) "no writable child"

                    match (f.store.Tasks parent.id).Head.state with
                    | TaskState.Done(Outcome.Failed _) -> ()
                    | state -> failtestf "Unexpected spawn result %O" state
            }

        testCase "workspace-free Sessions expose only workspace-independent adapters"
        <| fun () ->
            use f = fixture id

            let adapters =
                [
                    tool "read" ToolEffect.ReadOnly within (fun _ _ -> returned "ok")
                    tool "web_fetch" ToolEffect.ControlledNetwork within (fun _ _ -> returned "ok")
                    tool "shell" ToolEffect.IsolatedWrite within (fun _ _ -> returned "ok")
                    { tool "skill" ToolEffect.ReadOnly within (fun _ _ -> returned "ok") with
                        requiresWorkspace = false
                    }
                    tool "external" ToolEffect.HostOrExternal within (fun _ _ -> returned "ok")
                ]

            let catalog =
                ToolCatalog(
                    { f.config with
                        toolSnapshot = fun () -> ToolSnapshot.defaults adapters
                    },
                    fun _ -> true
                )

            let root =
                createdIn
                    f
                    { settings PermissionMode.Bypass with
                        workspace = Workspace.None
                    }

            Expect.equal
                (catalog.Adapters root |> Map.keys |> Set.ofSeq)
                (set [ "web_fetch"; "skill" ])
                "no file or shell adapter"

            Expect.equal f.config.worktrees.maxActive 16 "default worktree capacity"
            Expect.equal f.config.maxGroupAutoHops 24 "default relay limit"
    ]
