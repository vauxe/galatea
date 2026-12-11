module internal Galatea.Agent.HostWorktreesTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

module J = JsonOutput

let worktreeReclamationTests =
    let owned (f: Fixture) =
        let wt =
            acquireWorktree f.store (SessionId "writer") "/repo" None CancellationToken.None
            |> _.Result
            |> Result.defaultWith failtest

        wt,
        createdIn
            f
            { settings PermissionMode.Bypass with
                workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
            }

    [
        testCaseTask "apply admits only sealed trees and checks reclaim eligibility before the adapter"
        <| fun () ->
            task {
                let calls = ConcurrentQueue<string>()
                let gate, release = signal (), signal ()

                use f =
                    fixture (fun c ->
                        { c with
                            worktrees.apply =
                                fun wt target ct ->
                                    task {
                                        calls.Enqueue wt.id
                                        gate.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync(ct)
                                        return Ok target
                                    }
                            worktrees.reclaim = fun _ _ -> Task.FromResult(Error "cannot remove checkout")
                        })

                let wt, owner = owned f

                let apply reclaim =
                    f.host.ApplyWorktree(wt.id, "/target", reclaim, CancellationToken.None)

                let! active = apply false
                Expect.equal active (Error "A sealed managed worktree is required.") "active refusal"
                Expect.isOk (f.store.SealWorktree(wt.id, Some "dirty", f.config.clock ())) "sealed with owner open"
                let! openOwner = apply true

                Expect.equal
                    openOwner
                    (Error "Cannot reclaim a worktree while its owner Session is open.")
                    "owner preflight"

                let borrower =
                    createdIn
                        f
                        { owner.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadOnly)
                        }

                f.host.Close owner.id
                do! settle f
                let! borrowed = apply true

                Expect.equal
                    borrowed
                    (Error "Cannot reclaim a worktree while an open Session mounts it.")
                    "borrower preflight"

                Expect.isEmpty calls "no apply before authorization"
                let applying = apply false

                try
                    do! gate.Task.WaitAsync within
                    let! duplicate = apply false
                    let! reclaim = f.host.ReclaimWorktree(wt.id, CancellationToken.None)
                    let! seal = f.host.AwaitClosedWorktree owner.id
                    Expect.equal duplicate (Error "The worktree is busy.") "apply shares admission"
                    Expect.equal reclaim (Error "The worktree is busy.") "reclaim shares admission"
                    Expect.equal seal (Error "The worktree is busy.") "seal shares admission"
                    Expect.isTrue (f.host.Busy()) "hook tracked"
                finally
                    release.TrySetResult() |> ignore

                let! result = applying

                Expect.equal
                    (result |> Result.map (fun (row, stat) -> row.state, stat))
                    (Ok(WorktreeState.Sealed, "/target"))
                    "applied without reclaim"

                f.host.Close borrower.id
                let! partial = apply true

                Expect.equal
                    partial
                    (Error "Changes were applied to /target, but reclaiming the worktree failed: cannot remove checkout")
                    "honest partial success"

                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.ReclaimPending "retryable reclaim"
                let! pending = apply false
                Expect.equal pending (Error "A sealed managed worktree is required.") "cannot reapply pending tree"
                Expect.hasLength calls 2 "only accepted applies touched the target"
            }

        testCaseTask "agent_manage apply honors edit permissions, ownership and the reclaim option"
        <| fun () ->
            task {
                let applied = ConcurrentQueue<string * string>()
                let mutable rules = Permissions.empty
                let mutable conflict = false

                use f =
                    fixture (fun c ->
                        { c with
                            rules = fun () -> rules
                            model = fun _ -> commandModel ignore
                            worktrees.apply =
                                fun wt path _ ->
                                    applied.Enqueue(wt.id, path)
                                    Task.FromResult(if conflict then Error "conflict" else Ok "one file")
                        })

                let parent = createdIn f (settings PermissionMode.Bypass)

                let! acquired =
                    acquireWorktree f.store (SessionId "patch") "/work" None CancellationToken.None

                let wt = acquired |> Result.defaultWith failtest

                let origin =
                    f.store.Append(parent.id, MessageBody.Notice "delegate", f.config.clock ())

                let child =
                    f.store.CreateSession(
                        { parent.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        },
                        SessionLineage.Child(parent.id, origin.message.id),
                        None,
                        f.config.clock ()
                    )
                    |> Result.defaultWith failtest

                let sid = sessionText child.id

                let apply caller id reclaim =
                    let args =
                        match reclaim with
                        | None -> J.objectText [ "action", J.text "apply"; "session", J.text sid ]
                        | Some value ->
                            J.objectText [ "action", J.text "apply"; "reclaim", J.boolean value; "session", J.text sid ]

                    invoke f caller [ call id "agent_manage" args ]

                let refused caller id =
                    match outcomeOf f caller id with
                    | Outcome.Denied _ -> ()
                    | other -> failtestf "Expected permission denial, got %O" other

                apply parent "open" None
                do! settle f

                Expect.equal
                    (outcomeOf f parent "open")
                    (Outcome.Failed "A closed owned private child is required.")
                    "open child"

                f.host.Close child.id
                do! settle f
                let stranger = createdIn f parent.settings
                apply stranger "foreign" None
                do! settle f

                Expect.equal
                    (outcomeOf f stranger "foreign")
                    (Outcome.Failed "A closed owned private child is required.")
                    "foreign child"

                for id, mode, workspace in
                    [
                        "plan", PermissionMode.Plan, parent.settings.workspace
                        "readonly", PermissionMode.Bypass, Workspace.Dir("/work", WorkspaceAccess.ReadOnly)
                        "none", PermissionMode.Bypass, Workspace.None
                    ] do
                    f.host.Bind(
                        parent.id,
                        fun s ->
                            Ok
                                { s with
                                    mode = mode
                                    workspace = workspace
                                }
                    )
                    |> Result.defaultWith failtest

                    apply parent id None
                    do! settle f
                    refused parent id

                f.host.Bind(parent.id, fun _ -> Ok parent.settings)
                |> Result.defaultWith failtest

                let rule =
                    {
                        tool = "agent_manage"
                        pattern = Some "//work"
                    }

                rules <-
                    { Permissions.empty with
                        deny = [ rule ]
                    }

                apply parent "denied" None
                do! settle f
                refused parent "denied"
                Expect.isEmpty applied "denied calls never reached the adapter"

                rules <-
                    { Permissions.empty with
                        ask = [ rule ]
                    }

                f.host.Bind(parent.id, fun s -> Ok { s with mode = PermissionMode.Default })
                |> Result.defaultWith failtest

                apply parent "keep" None

                do!
                    eventually
                        (fun () ->
                            f.store.UnfinishedTasks parent.id
                            |> List.exists (fun t -> ActiveTaskState.isWaiting t.state))
                        "edit approval requested"

                Expect.isEmpty applied "no edit before approval"
                let pending = f.store.UnfinishedTasks parent.id |> List.exactlyOne
                f.host.Answer(pending.id, true) |> Result.defaultWith failtest
                do! settle f

                let check id state =
                    Expect.equal
                        (outcomeOf f parent id |> historyText)
                        (J.objectText
                            [
                                "applied", J.boolean true
                                "session_id", J.text sid
                                "stat", J.text "one file"
                                "target_dir", J.text "/work"
                                "worktree_id", J.text wt.id
                                "worktree_state", J.text state
                            ])
                        "apply receipt"

                check "keep" "sealed"
                rules <- Permissions.empty
                conflict <- true
                apply parent "conflict" (Some true)
                do! settle f
                Expect.equal (outcomeOf f parent "conflict") (Outcome.Failed "conflict") "adapter refusal"
                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Sealed "conflict leaves tree sealed"
                conflict <- false

                let changed () =
                    f.events |> Seq.filter ((=) (Event.SessionChanged child.id)) |> Seq.length

                let before = changed ()
                apply parent "reclaim" (Some true)
                do! settle f
                check "reclaim" "reclaimed"
                Expect.equal (changed ()) (before + 1) "reclaim publishes owner change"
                let! already = f.host.ApplyWorktree(wt.id, "/work", false, CancellationToken.None)
                Expect.equal already (Error "A sealed managed worktree is required.") "reclaimed refusal"
                Expect.equal (List.ofSeq applied) (List.replicate 3 (wt.id, "/work")) "applied to caller's directory"
            }

        testCaseTask "a creating row replaces its in-memory worktree slot while checkout is paused"
        <| fun () ->
            task {
                let entered, release = signal (), signal ()

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            worktrees.maxActive = 2
                            worktrees.acquire =
                                fun (SessionId id) dir lease ct ->
                                    task {
                                        let wt =
                                            {
                                                id = id
                                                repoRoot = dir
                                                path = "/trees/" + id
                                                baseCommit = "base"
                                            }

                                        lease.Register(wt, c.clock ()) |> Result.defaultWith failtest

                                        if id = "first" then
                                            entered.SetResult()
                                            do! release.Task.WaitAsync(ct)

                                        return store.ActivateWorktree(id, c.clock ()) |> Result.map (fun () -> wt)
                                    }
                        })

                let acquire id =
                    f.host.AcquireWorktree (SessionId id) "/repo" CancellationToken.None

                let first = acquire "first"

                try
                    do! entered.Task.WaitAsync within

                    let! reclaim =
                        f.host.ReclaimWorktree("first", CancellationToken.None).WaitAsync within

                    Expect.equal reclaim (Error "The worktree is busy.") "registered checkout excludes reclaim"
                    let! second = acquire "second"
                    Expect.isOk second "one more physical checkout fits"
                    let! third = acquire "third"
                    Expect.isError third "two distinct active or creating rows exhaust capacity"
                finally
                    release.TrySetResult() |> ignore

                let! resumed = first
                Expect.isOk resumed "first checkout activates"
            }

        testCaseTask "checkout admission covers ownership commit and rollback"
        <| fun () ->
            task {
                for commit in [ true; false ] do
                    let committing, complete = signal (), signal ()
                    let rollingBack, cleanup = signal (), signal ()

                    use f =
                        fixtureWithStore (fun store c ->
                            { c with
                                worktrees.acquire = fun id repo slot ct -> acquireWorktree store id repo (Some slot) ct
                            })

                    let finish wt _ =
                        task {
                            committing.SetResult()
                            do! complete.Task.WaitAsync within

                            if commit then
                                return
                                    f.host.CreateSession(
                                        f.store,
                                        { settings PermissionMode.Default with
                                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                                        }
                                    )
                                    |> Result.map _.id
                            else
                                Expect.isOk
                                    (f.store.MarkUnclaimedWorktreeForReclaim(wt.id, f.config.clock ()))
                                    "rollback reserved"

                                rollingBack.SetResult()
                                do! cleanup.Task.WaitAsync within
                                Expect.isTrue (f.store.RemoveReclaimedWorktree wt.id) "rollback removed row"
                                return Error "creation refused"
                        }

                    let id = "creating-root"

                    let creating =
                        f.host.WithWorktreeCheckout(SessionId id, "/repo", CancellationToken.None, finish)

                    let reclaim () =
                        f.host.ReclaimWorktree(id, CancellationToken.None).WaitAsync within

                    let assertBusy state =
                        task {
                            Expect.equal (f.store.GetWorktree id).Value.state state "checkout is paused"
                            let! attempted = reclaim ()
                            Expect.equal attempted (Error "The worktree is busy.") "exclusive until completion"
                            Expect.isTrue (f.host.Busy()) "checkout is tracked"
                        }

                    try
                        do! committing.Task.WaitAsync within
                        do! assertBusy WorktreeState.Active
                        complete.SetResult()

                        if not commit then
                            do! rollingBack.Task.WaitAsync within
                            do! assertBusy WorktreeState.ReclaimPending
                    finally
                        complete.TrySetResult() |> ignore
                        cleanup.TrySetResult() |> ignore

                    let! created = creating.WaitAsync within
                    let! afterward = reclaim ()

                    if commit then
                        let owner = created |> Result.defaultWith failtest
                        Expect.equal (f.store.GetWorktree id).Value.ownerSession (Some owner) "ownership committed"

                        Expect.equal
                            afterward
                            (Error "Cannot reclaim an active worktree. Close its Session first.")
                            "reclaim now checks durable ownership"
                    else
                        Expect.equal created (Error "creation refused") "rollback preserves the create refusal"
                        Expect.equal afterward (Error "The worktree is unavailable.") "rollback removed the checkout"
            }

        testCaseTask "host admission limits concurrent spawns through an uncapped custom reservation hook"
        <| fun () ->
            task {
                let entered, release = signal (), signal ()
                let mutable calls = 0

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            worktrees.maxActive = 1
                            model = fun _ -> commandModel ignore
                            worktrees.acquire =
                                fun (SessionId id) repo lease ct ->
                                    task {
                                        Interlocked.Increment(&calls) |> ignore
                                        entered.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync(ct)

                                        let wt: WorktreeRef =
                                            {
                                                id = id
                                                repoRoot = repo
                                                path = "/trees/" + id
                                                baseCommit = "base"
                                            }

                                        return
                                            lease.Register(wt, c.clock ())
                                            |> Result.bind (fun () -> store.ActivateWorktree(id, c.clock ()))
                                            |> Result.map (fun () -> wt)
                                    }
                        })

                let a, b =
                    createdIn f (settings PermissionMode.Bypass), createdIn f (settings PermissionMode.Bypass)

                let spawn parent =
                    invoke f parent [ call "acquire" "agent_spawn" """{"prompt":"work","workspace":"worktree"}""" ]

                try
                    spawn a
                    do! entered.Task.WaitAsync within
                    spawn b

                    do!
                        eventually
                            (fun () -> hasResult "acquire" (fun _ -> true) (f.Bodies b.id))
                            "second admission settled during acquisition"

                    Expect.equal
                        (outcomeOf f b "acquire")
                        (Outcome.Failed(StoreWorktrees.activeLimitError 1))
                        "second hook refused"
                finally
                    release.TrySetResult() |> ignore

                do! settle f
                Expect.equal (calls, f.store.ActiveWorktreeCount()) (1, 1) "only one uncapped hook registered a tree"
            }

        testCaseTask "worktree creation limit covers concurrent reservations and releases capacity on close"
        <| fun () ->
            task {
                let acquisitions = ConcurrentQueue<SessionId>()
                let worker = FakeModel()
                let parentModel = commandModel ignore
                let reserved, register = signal (), signal ()

                let acquire (SessionId id) dir (lease: WorktreeCheckout) (ct: CancellationToken) =
                    task {
                        if id = "1" then
                            reserved.SetResult()
                            do! register.Task.WaitAsync ct

                        let wt =
                            {
                                id = id
                                baseCommit = "base"
                                repoRoot = dir
                                path = "/trees/" + id
                            }

                        return lease.Register(wt, DateTimeOffset.UtcNow) |> Result.map (fun () -> wt)
                    }

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            worktrees.maxActive = 1
                            model = fun s -> if s.model = "worker" then worker.Adapter else parentModel
                            worktrees.acquire =
                                fun id dir lease ct ->
                                    if dir = "/reservation" then
                                        acquire id dir lease ct
                                    else
                                        acquisitions.Enqueue id
                                        acquireWorktree store id dir (Some lease) ct
                            worktrees.seal = fun _ _ -> Task.FromResult(Ok { clean = true; diffSummary = None })
                        })

                let reserve n =
                    f.host.AcquireWorktree (SessionId(string n)) "/reservation" CancellationToken.None

                let first = reserve 1

                try
                    do! reserved.Task.WaitAsync within

                    let! attempts =
                        [|
                            for i in 2..12 -> Task.Run<Result<WorktreeRef, string>>(fun () -> reserve i)
                        |]
                        |> Task.WhenAll
                        |> fun completed -> completed.WaitAsync within

                    Expect.isTrue (Array.forall Result.isError attempts) "in-flight reservation exhausts capacity"
                    Expect.equal (f.store.ActiveWorktreeCount()) 0 "checkout has not registered yet"
                finally
                    register.TrySetResult() |> ignore

                let! first = first
                let wt = first |> Result.defaultWith failtest
                Expect.equal (f.store.ActiveWorktreeCount()) 1 "single reservation won"
                let parent = createdIn f (settings PermissionMode.Bypass)

                let spawn id =
                    invoke
                        f
                        parent
                        [
                            call
                                id
                                "agent_spawn"
                                """{"prompt":"work","workspace":"worktree","model":"worker","wait":true}"""
                        ]

                spawn "full"
                do! settle f

                Expect.equal
                    (outcomeOf f parent "full")
                    (Outcome.Failed(StoreWorktrees.activeLimitError 1))
                    "creating counts towards capacity"

                Expect.isEmpty acquisitions "fast refusal before acquiring"

                f.store.ActivateWorktree(wt.id, f.config.clock ())
                |> Result.defaultWith failtest

                let owner =
                    createdIn
                        f
                        { parent.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        }

                f.host.Close owner.id
                do! settle f
                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Reclaimed "clean close reclaimed"
                worker.Reply(fun _ -> turn "done" [])
                spawn "next"
                do! settle f
                Expect.hasLength acquisitions 1 "new worker admitted"
                let child = f.store.DirectChildren parent.id |> List.exactlyOne
                Expect.isFalse (child.closed || child.autoClose) "writable worker stays open by default"
                Expect.equal (f.store.ActiveWorktreeCount()) 1 "replacement active"
            }

        testCase "an unclaimed checkout and an overlapping read-only directory cannot be admitted together"
        <| fun () ->
            use f = fixture id

            let wt =
                {
                    id = "unclaimed"
                    repoRoot = "/repo"
                    path = "/managed/unclaimed"
                    baseCommit = "base"
                }

            let now = f.config.clock ()

            let mount =
                { settings PermissionMode.Default with
                    workspace = Workspace.Dir("/managed", WorkspaceAccess.ReadOnly)
                }

            let mounted = createdIn f mount
            let other = createdIn f (settings PermissionMode.Default)

            Expect.isError (f.store.ReserveWorktree(wt, now)) "an open read-only directory blocks reservation"
            f.host.Close mounted.id
            Expect.isOk (f.store.ReserveWorktree(wt, now)) "a closed directory does not block reservation"

            let assertBlocked () =
                Expect.isError (f.host.CreateSession(f.store, mount)) "a new reader cannot borrow the checkout"
                Expect.isError (f.store.Bind(other.id, fun _ -> mount)) "rebinding cannot borrow the checkout"

            assertBlocked ()
            Expect.isOk (f.store.ActivateWorktree(wt.id, now)) "checkout activates before it has an owner"
            assertBlocked ()

            Expect.isOk (f.store.MarkUnclaimedWorktreeForReclaim(wt.id, now)) "failed creation can discard the checkout"

            Expect.isError
                (f.store.MarkUnclaimedWorktreeForReclaim(wt.id, now))
                "a second discard cannot take over pending reclamation"

            Expect.equal
                (f.store.GetWorktree wt.id).Value.state
                WorktreeState.ReclaimPending
                "the first discard owns it"

            Expect.isTrue (f.store.RemoveReclaimedWorktree wt.id) "the unclaimed reservation is removed"
            Expect.isOk (f.host.CreateSession(f.store, mount)) "the read-only directory is available after cleanup"

        testCaseTask "directory-mounted Group member blocks auto reclaim, explicit reclaim and delete"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            worktrees.seal = fun _ _ -> Task.FromResult(Ok { clean = true; diffSummary = None })
                        })

                let wt, owner = owned f

                let borrower =
                    { settings PermissionMode.Bypass with
                        workspace = Workspace.Dir(Path.Combine(wt.path, "subdir"), WorkspaceAccess.ReadOnly)
                    }

                f.host.CreateGroup(
                    GroupId "mounted",
                    "team",
                    [
                        GroupMemberEdit.Add(GroupMemberSession.Create(SessionId "borrower", borrower), "review", true)
                    ]
                )
                |> Result.defaultWith failtest
                |> ignore

                Expect.equal (f.store.OpenWorktreeBorrowerCount wt.id) 1 "overlapping directory borrower"
                f.host.Close owner.id
                do! settle f
                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Sealed "auto reclaim blocked"
                let! reclaim = f.host.ReclaimWorktree(wt.id, CancellationToken.None)
                Expect.isError reclaim "explicit reclaim blocked"
                let! deleted = f.host.Delete(owner.id, true)
                Expect.isError deleted "delete blocked"
            }

        for apply in [ false; true ] do
            testCaseTask $"reclaim remains busy until SessionChanged publication completes (apply=%b{apply})"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    use release = new ManualResetEventSlim()
                    let mutable block = false

                    use f =
                        fixture (fun c ->
                            { c with
                                worktrees.seal =
                                    fun _ _ ->
                                        Task.FromResult(
                                            Ok
                                                {
                                                    clean = false
                                                    diffSummary = Some "edit"
                                                }
                                        )
                                worktrees.apply = fun _ _ _ -> Task.FromResult(Ok "applied")
                                worktrees.reclaim = fun _ _ -> Task.FromResult(Ok())
                                publish =
                                    fun e ->
                                        match e with
                                        | Event.SessionChanged _ when block ->
                                            entered.TrySetResult() |> ignore

                                            if not (release.Wait within) then
                                                failtest "publication timed out"
                                        | _ -> ()
                            })

                    let wt, owner = owned f
                    f.host.Close owner.id
                    do! settle f
                    block <- true

                    let reclaim =
                        if apply then
                            task {
                                let! result = f.host.ApplyWorktree(wt.id, "/repo", true, CancellationToken.None)
                                return Result.map fst result
                            }
                        else
                            f.host.ReclaimWorktree(wt.id, CancellationToken.None)

                    try
                        do! entered.Task.WaitAsync within
                        Expect.isTrue (f.host.Busy()) "publication keeps the host alive"
                        let! idle = f.host.WhenIdle(TimeSpan.FromMilliseconds 25.)
                        Expect.isFalse idle "idle waits for publication"
                    finally
                        release.Set()

                    let! row = reclaim
                    Expect.isOk row "reclaim completes"
                    do! settle f
                }

        for clean, borrowed in [ true, false; true, true; false, false ] do
            testCaseTask $"closing and reclaiming a worktree (clean=%b{clean}, borrowed=%b{borrowed})"
            <| fun () ->
                task {
                    let removals = ConcurrentQueue<string>()
                    let summary = if clean then None else Some "one new commit"

                    use f =
                        fixture (fun cfg ->
                            { cfg with
                                worktrees.seal =
                                    fun _ _ -> Task.FromResult(Ok { diffSummary = summary; clean = clean })
                                worktrees.reclaim =
                                    fun wt _ ->
                                        removals.Enqueue wt.id
                                        Task.FromResult(Ok())
                            })

                    let wt, owner = owned f

                    let row () =
                        f.store.ListWorktrees() |> List.exactlyOne

                    let reclaim () =
                        f.host.ReclaimWorktree(wt.id, CancellationToken.None)

                    let! active = reclaim ()

                    Expect.equal
                        active
                        (Error "Cannot reclaim an active worktree. Close its Session first.")
                        "active writer refused"

                    let reviewer =
                        if borrowed then
                            Some(
                                createdIn
                                    f
                                    { settings PermissionMode.Bypass with
                                        workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadOnly)
                                    }
                            )
                        else
                            None

                    Expect.equal
                        (f.store.OpenWorktreeBorrowerCount wt.id)
                        (if borrowed then 1 else 0)
                        "counts open blind reviewers"

                    f.store.Append(owner.id, MessageBody.Notice "retained history", f.config.clock ())
                    |> ignore

                    let history = f.store.Log owner.id

                    if borrowed then
                        let! refused = f.host.Delete(owner.id, true)

                        Expect.equal
                            refused
                            (Error(
                                DeleteSessionError.StorageFailure
                                    "Cannot delete while an open Session borrows this worktree."
                            ))
                            "forced deletion refuses before stopping the owner"

                        Expect.isFalse
                            (f.store.Session owner.id).Value.closed
                            "borrower refusal preserves the active owner"

                    if not clean then
                        f.store.SealWorktree(wt.id, None, f.config.clock ())
                        |> Result.defaultWith failtest

                        let! openOwner = reclaim ()

                        Expect.equal
                            openOwner
                            (Error "Cannot reclaim a worktree while its owner Session is open.")
                            "sealed open owner refused"

                    f.host.Close owner.id
                    do! settle f
                    let auto = clean && not borrowed

                    Expect.equal
                        (row ()).state
                        (if auto then
                             WorktreeState.Reclaimed
                         else
                             WorktreeState.Sealed)
                        "safe automatic reclaim"

                    Expect.equal removals.Count (if auto then 1 else 0) "physical removal follows state"
                    Expect.contains (List.ofSeq f.events) (Event.SessionChanged owner.id) "owner refresh"

                    match reviewer with
                    | None -> ()
                    | Some reviewer ->
                        let! refused = reclaim ()

                        Expect.equal
                            refused
                            (Error "Cannot reclaim a worktree while an open Session mounts it.")
                            "explicit borrower protection"

                        let! deletion = f.host.Delete(owner.id, false)

                        Expect.equal
                            deletion
                            (Error(
                                DeleteSessionError.StorageFailure
                                    "Cannot delete while an open Session borrows this worktree."
                            ))
                            "delete borrower protection"

                        Expect.equal (row ()).state WorktreeState.Sealed "refusals leave tree mountable"
                        Expect.isEmpty removals "no physical removal"
                        f.host.Close reviewer.id

                    if not auto then
                        f.events.Clear()
                        let! reclaimed = reclaim ()
                        Expect.equal reclaimed (Ok(row ())) "explicit reclaim returns the refreshed audit row"

                        Expect.contains
                            (List.ofSeq f.events)
                            (Event.SessionChanged owner.id)
                            "explicit reclaim publishes owner change"

                    let audit = row ()

                    Expect.equal
                        (audit.state, audit.ownerSession, audit.diffSummary)
                        (WorktreeState.Reclaimed, Some owner.id, summary)
                        "audit survives"

                    Expect.isTrue (f.store.Session owner.id).Value.closed "owner retained"
                    Expect.equal (f.store.Log owner.id) history "history unchanged"
                    let! repeated = reclaim ()
                    Expect.equal repeated (Error "The worktree has already been reclaimed.") "terminal state"
                    let! reseal = f.host.AwaitClosedWorktree owner.id
                    Expect.equal reseal (Ok(Some audit)) "await after reclamation is idempotent"

                    Expect.isError
                        (f.store.SealWorktree(wt.id, None, f.config.clock ()))
                        "cannot revive a reclaimed row"

                    let reuse = { wt with id = "replacement" }

                    Expect.isOk
                        (f.store.ReserveWorktree(reuse, f.config.clock ()))
                        "reclaimed history allows path reuse"

                    let! deleted = f.host.Delete(owner.id, false)
                    Expect.isOk deleted "delete removes the owner and audit row"
                    Expect.isNone (f.store.GetWorktree wt.id) "old registration deleted"

                    for borrower in Option.toList reviewer do
                        Expect.equal
                            (f.store.Session borrower.id).Value.settings.workspace
                            (Workspace.Dir(wt.path, WorkspaceAccess.ReadOnly))
                            "the closed borrower retains its historical working directory"

                    Expect.isSome (f.store.GetWorktree reuse.id) "new registration preserved"
                    Expect.equal (List.ofSeq removals) [ wt.id ] "physical removal happened once"
                }

        testCaseTask "auto-reclaim failure is retryable and concurrent removals never enter the hook"
        <| fun () ->
            task {
                let gate () =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let entered, release, retrying, finish = gate (), gate (), gate (), gate ()
                let mutable calls = 0

                use f =
                    fixture (fun cfg ->
                        { cfg with
                            worktrees.seal = fun _ _ -> Task.FromResult(Ok { diffSummary = None; clean = true })
                            worktrees.reclaim =
                                fun _ _ ->
                                    task {
                                        if Interlocked.Increment(&calls) = 1 then
                                            entered.SetResult()
                                            do! release.Task
                                            return Error "remove failed"
                                        else
                                            retrying.SetResult()
                                            do! finish.Task
                                            return Ok()
                                    }
                        })

                let wt, owner = owned f

                let reclaim () =
                    f.host.ReclaimWorktree(wt.id, CancellationToken.None)

                f.host.Close owner.id

                try
                    do! entered.Task.WaitAsync within
                    let! busy = reclaim ()
                    Expect.equal busy (Error "The worktree is busy.") "seal owns physical cleanup"
                finally
                    release.TrySetResult() |> ignore

                do! settle f
                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.ReclaimPending "durable retry marker"

                Expect.contains
                    (f.Bodies owner.id)
                    (MessageBody.Notice "Worktree seal failed: remove failed")
                    "failed close reported"

                let retry = reclaim ()

                try
                    do! retrying.Task.WaitAsync within
                    let! idle = f.host.WhenIdle TimeSpan.Zero
                    Expect.isFalse idle "explicit removal participates in idle drain"
                    let! busy = reclaim ()
                    Expect.equal busy (Error "The worktree is busy.") "second explicit reclaim refused"
                    let! deletion = f.host.Delete(owner.id, false)

                    Expect.equal
                        deletion
                        (Error(DeleteSessionError.StorageFailure "The worktree is busy."))
                        "delete cannot race physical removal"
                finally
                    finish.TrySetResult() |> ignore

                let! completed = retry
                Expect.equal (completed |> Result.map _.state) (Ok WorktreeState.Reclaimed) "retry succeeds"
                Expect.equal calls 2 "exactly one attempt and one retry"
            }
    ]
