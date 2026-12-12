module internal Galatea.Agent.HostPrivateChildrenTests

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

let privateChildTests =
    [
        testCaseTask "an agent cannot supply the first provider binding for a restored child"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            resolveBindModel =
                                fun s _ ->
                                    Ok
                                        { s with
                                            providerProfile = Some "agent selection"
                                        }
                        })

                let parent = createdIn f (settings PermissionMode.Bypass)
                let child = childOf f parent
                f.store.PrepareRestore()

                f.host.Bind(
                    parent.id,
                    fun s ->
                        Ok
                            { s with
                                providerProfile = Some "user selection"
                                mode = PermissionMode.Bypass
                            }
                )
                |> Result.defaultWith failtest

                let (SessionId sid) = child.id

                let arguments =
                    J.objectText
                        [
                            "action", J.text "bind_model"
                            "session", J.text sid
                            "provider", J.text "other"
                        ]

                f.model.Reply(fun _ -> turn "" [ call "bind" "agent_manage" arguments ])
                f.model.Reply(fun _ -> turn "done" [])
                send f parent.id "bind the child"
                do! settle f

                Expect.isTrue
                    (f.Bodies parent.id
                     |> List.exists (function
                         | MessageBody.Result("bind", TaskReply.Finished(Outcome.Failed reason)) ->
                             reason.Contains("Restored Session", StringComparison.Ordinal)
                         | _ -> false))
                    "the first selection belongs to the user"

                Expect.isNone (f.store.RequireSession child.id).settings.providerProfile "child remains unbound"
            }
        testCaseTask "a private writer edits the same checkout across turns and its parent manages its lifetime"
        <| fun () ->
            task {
                let worker = FakeModel()
                let seals = ConcurrentQueue<string>()

                let parentModel = commandModel ignore

                use f =
                    fixtureWithStore (fun store cfg ->
                        let writer =
                            { tool "write" ToolEffect.IsolatedWrite Timeout.InfiniteTimeSpan (fun _ _ ->
                                  returned "written") with
                                target = fun _ _ -> Ok Target.Nothing
                                run =
                                    fun ctx args _ ->
                                        File.AppendAllText(Path.Combine(ctx.settings.directory.Value, "edits"), args)

                                        Task.FromResult(
                                            ToolResult.ofOutcome (Outcome.Returned [ Part.Text "written" ])
                                        )
                            }

                        { cfg with
                            model = fun s -> if s.model = "parent" then parentModel else worker.Adapter
                            resolveSpawn = fun req -> Ok { req.parent with model = "worker" }
                            resolveBindModel =
                                fun s req ->
                                    Ok
                                        { s with
                                            model = defaultArg req.model s.model
                                            providerProfile = req.provider |> Option.orElse s.providerProfile
                                            effort = req.effort |> Option.defaultValue s.effort
                                        }
                            worktrees.acquire =
                                fun (SessionId id) repo lease _ ->
                                    let wt: WorktreeRef =
                                        {
                                            id = id
                                            repoRoot = repo
                                            path = Path.Combine(store.Directory, id)
                                            baseCommit = "base"
                                        }

                                    Directory.CreateDirectory wt.path |> ignore

                                    lease.Register(wt, cfg.clock ())
                                    |> Result.bind (fun () -> store.ActivateWorktree(id, cfg.clock ()))
                                    |> Result.map (fun () -> wt)
                                    |> Task.FromResult
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                            worktrees.seal =
                                fun wt _ ->
                                    seals.Enqueue wt.id

                                    Task.FromResult(
                                        Ok
                                            {
                                                diffSummary = Some "modified edits"
                                                clean = false
                                            }
                                    )
                        })

                let parent =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            model = "parent"
                            tools = Set.add "write" (settings PermissionMode.Bypass).tools
                        }

                let invoke calls = send f parent.id (encodeCalls calls)

                let result id =
                    f.Bodies parent.id
                    |> List.pick (function
                        | MessageBody.Result(callId, TaskReply.Finished outcome) when id = callId -> Some outcome
                        | _ -> None)

                let receipt id =
                    result id |> historyText |> System.Text.Json.JsonElement.Parse

                let finished id =
                    eventually
                        (fun () ->
                            hasResult
                                id
                                (function
                                | TaskReply.Finished _ -> true
                                | _ -> false)
                                (f.Bodies parent.id))
                        "inline tool result"

                let first =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                worker.ReplyAsync(fun _ ct ->
                    task {
                        do! first.Task.WaitAsync(ct)
                        return turn "" [ call "edit1" "write" "one" ]
                    })

                let replying =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let finishReply =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                worker.ReplyAsync(fun _ ct ->
                    task {
                        replying.SetResult()
                        do! finishReply.Task.WaitAsync(ct)
                        return turn "first reply" []
                    })

                invoke [ call "spawn" "agent_spawn" """{"workspace":"worktree","prompt":"edit"}""" ]

                try
                    do! finished "spawn"
                    Expect.isEmpty (f.store.UnfinishedTasks parent.id) "parent is free while the child is blocked"
                finally
                    first.TrySetResult() |> ignore

                do! replying.Task.WaitAsync within
                let child = f.store.DirectChildren parent.id |> List.exactlyOne
                let sid = sessionText child.id
                let wt = Workspace.ownedWorktree child.settings.workspace |> Option.get
                let spawn = receipt "spawn"
                let prompt = f.store.AgentInputs child.id |> List.head |> fst
                let (MessageId input) = prompt.message.id
                Expect.equal (spawn.GetProperty("input_id").GetString()) input "the durable delegated input"
                Expect.isSome (f.store.Task(TaskId input)) "the parent call owns that receipt"

                for key, expected in [ "session_id", sid; "worktree_id", wt.id; "base_commit", wt.baseCommit ] do
                    Expect.equal (spawn.GetProperty(key: string).GetString()) expected key

                let follow text =
                    J.objectText [ "message", J.text text; "session", J.text sid ]

                let manage id action =
                    call id "agent_manage" (J.objectText [ "action", J.text action; "session", J.text sid ])

                worker.Reply(fun _ -> turn "" [ call "edit2" "write" "two" ])
                worker.Reply(fun _ -> turn "second reply" [])

                try
                    invoke [ call "round2" "agent_send" (follow "edit again") ]
                    do! finished "round2"
                    Expect.isTrue (f.store.HasQueued child.id) "second round queued during the first answer"
                finally
                    finishReply.TrySetResult() |> ignore

                do! settle f

                Expect.equal
                    (File.ReadAllText(Path.Combine(wt.path, "edits")))
                    "onetwo"
                    "both writes reached the same checkout"

                let peerReports () =
                    f.Bodies parent.id
                    |> List.choose (function
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session id), parts) when id = child.id -> Some parts
                        | _ -> None)

                Expect.equal
                    (peerReports ())
                    [ [ Part.Text "first reply" ]; [ Part.Text "second reply" ] ]
                    "identical peer delivery"

                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Active "writer is active"

                let binding =
                    J.objectText
                        [
                            "action", J.text "bind_model"
                            "model", J.text "worker2"
                            "provider", J.text "provider"
                            "reasoning_effort", J.text "high"
                            "session", J.text sid
                        ]

                worker.Block()
                invoke [ call "work" "agent_send" (follow "wait") ]
                do! eventually (fun () -> worker.Requests.Length = 5) "child is stepping"
                invoke [ call "busy" "agent_manage" binding; manage "stop" "stop" ]
                do! settle f

                match result "busy" with
                | Outcome.Failed text -> Expect.stringContains text "idle" "busy binding refused"
                | other -> failtestf "unexpected binding %O" other

                Expect.isTrue ((receipt "stop").GetProperty("stopped").GetBoolean()) "stop returned"
                Expect.isFalse (f.store.Session child.id).Value.closed "stopping preserves child"
                Expect.isEmpty seals "stopping preserves worktree"

                let invalidArgs =
                    [
                        for action in [ "stop"; "bind_model"; "close" ] do
                            J.objectText [ "action", J.text action; "reclaim", J.boolean true; "session", J.text sid ]
                        J.objectText [ "action", J.text "apply"; "reclaim", J.text "true"; "session", J.text sid ]
                        J.objectText [ "action", J.text "stop"; "provider", J.text "extra"; "session", J.text sid ]
                        J.objectText [ "action", J.text "close"; "model", J.text "extra"; "session", J.text sid ]
                        J.objectText [ "action", J.text "bind_model"; "session", J.text sid ]
                        J.objectText [ "action", J.text "bind_model"; "model", J.text " "; "session", J.text sid ]
                        J.objectText
                            [
                                "action", J.text "bind_model"
                                "provider", J.number 1L
                                "session", J.text sid
                            ]
                    ]

                invoke (invalidArgs |> List.mapi (fun i args -> call (string i) "agent_manage" args))
                do! settle f

                for i in 0 .. invalidArgs.Length - 1 do
                    Expect.equal
                        (result (string i))
                        (Outcome.Failed "Invalid agent_manage arguments.")
                        "strict arguments"

                Expect.isTrue
                    (f.host.ContextBreakdown child.id).Value.anchoredToReported
                    "the child has a reported input anchor before rebinding"

                invoke [ call "bind" "agent_manage" binding ]
                do! settle f

                Expect.isFalse
                    (f.host.ContextBreakdown child.id).Value.anchoredToReported
                    "agent_manage bind_model invalidates the child's reported input anchor"

                Expect.equal
                    (result "bind" |> historyText)
                    (J.objectText
                        [
                            "model", J.text "worker2"
                            "provider", J.text "provider"
                            "reasoning_effort", J.text "high"
                            "session_id", J.text sid
                        ])
                    "resolved binding"

                let bound = (f.store.Session child.id).Value.settings

                Expect.equal
                    (bound.providerProfile, bound.model, bound.effort)
                    (Some "provider", "worker2", Some "high")
                    "stored binding"

                let sibling = childOf f parent
                invoke [ manage "close" "close"; call "too-late" "agent_send" (follow "late") ]
                do! settle f

                Expect.equal
                    (result "close" |> historyText)
                    (J.objectText
                        [
                            "closed", J.boolean true
                            "diff_summary", J.text "modified edits"
                            "session_id", J.text sid
                            "worktree_id", J.text wt.id
                            "worktree_state", J.text "sealed"
                        ])
                    "settled close receipt"

                Expect.equal
                    (result "too-late")
                    (Outcome.Failed "No open child Session has that ID.")
                    "same-turn calls execute in order"

                Expect.isFalse (f.store.Session sibling.id).Value.closed "closing one child leaves its sibling open"
                Expect.equal (List.ofSeq seals) [ wt.id ] "sealed exactly once"
            }

        for workspace, keepOpen in [ "none", false; "readonly", false; "readonly", true ] do
            testCaseTask $"private wait and auto-close across two rounds (%s{workspace}, keep open=%b{keepOpen})"
            <| fun () ->
                task {
                    let parentRequests = ConcurrentQueue<ModelRequest>()
                    let ended = ConcurrentQueue<SessionId>()
                    let worker = FakeModel()
                    let parentModel = commandModel parentRequests.Enqueue

                    use f =
                        fixture (fun c ->
                            { c with
                                model = fun s -> if s.model = "worker" then worker.Adapter else parentModel
                                onSessionEnded = ended.Enqueue
                            })

                    let parent = createdIn f (settings PermissionMode.Bypass)
                    let first, second = signal (), signal ()

                    for gate, text in [ first, "first report"; second, "second report" ] do
                        worker.ReplyAsync(fun _ ct ->
                            task {
                                do! gate.Task.WaitAsync(ct)
                                return turn text []
                            })

                    let args =
                        if keepOpen then
                            J.objectText
                                [
                                    "auto_close", J.boolean false
                                    "model", J.text "worker"
                                    "prompt", J.text "work"
                                    "wait", J.boolean true
                                    "workspace", J.text workspace
                                ]
                        else
                            J.objectText
                                [
                                    "model", J.text "worker"
                                    "prompt", J.text "work"
                                    "wait", J.boolean true
                                    "workspace", J.text workspace
                                ]

                    invoke f parent [ call "spawn" "agent_spawn" args ]

                    try
                        do!
                            eventually
                                (fun () -> worker.Requests.Length = 1 && not (f.host.IsStepping parent.id))
                                "parent yielded on spawn"

                        Expect.equal parentRequests.Count 1 "no empty step after spawn"
                        let child = f.store.DirectChildren parent.id |> List.exactlyOne
                        Expect.equal child.autoClose (not keepOpen) "stored option"

                        let receipt =
                            outcomeOf f parent "spawn" |> historyText |> System.Text.Json.JsonElement.Parse

                        Expect.equal
                            (receipt.GetProperty("auto_close").GetBoolean())
                            child.autoClose
                            "receipt agrees with store"

                        if keepOpen then
                            first.SetResult()
                            do! settle f

                            Expect.isFalse
                                (f.store.Session child.id).Value.closed
                                "explicit opt-out keeps reviewer open"

                        let before = parentRequests.Count

                        invoke
                            f
                            parent
                            [
                                call
                                    "send"
                                    "agent_send"
                                    (J.objectText
                                        [
                                            "message", J.text "follow up"
                                            "session", J.text (sessionText child.id)
                                            "wait", J.boolean true
                                        ])
                            ]

                        do!
                            eventually
                                (fun () ->
                                    (f.store.Tasks parent.id |> List.exists (fun t -> t.callId = "send"))
                                    && not (f.host.IsStepping parent.id))
                                "parent yielded on send"

                        Expect.equal parentRequests.Count (before + 1) "no empty step after send"

                        if not keepOpen then
                            Expect.isTrue
                                (f.store.HasQueued(child.id, requiringStep = true))
                                "accepted overlapping send"

                            first.SetResult()

                        do! eventually (fun () -> worker.Requests.Length = 2) "child handles second message"
                        Expect.isFalse (f.store.Session child.id).Value.closed "open through the follow-up"
                        second.SetResult()
                        do! settle f

                        let reports =
                            f.Bodies parent.id
                            |> List.choose (function
                                | MessageBody.Input(Source.Peer(PeerOrigin.Session id), parts) when id = child.id ->
                                    Some(Part.text parts)
                                | _ -> None)

                        Expect.equal reports [ "first report"; "second report" ] "both reports delivered once"
                        Expect.equal (f.store.Session child.id).Value.closed (not keepOpen) "close after draining queue"
                        Expect.equal (List.ofSeq ended) (if keepOpen then [] else [ child.id ]) "auto-close cleanup"
                    finally
                        first.TrySetResult() |> ignore
                        second.TrySetResult() |> ignore
                }

        testCaseTask "rewind discards an agent_send report while its auto-closing writer is sealing"
        <| fun () ->
            task {
                let finishFirst, sealing, releaseSeal = signal (), signal (), signal ()
                let worker = FakeModel()
                let parentModel = commandModel ignore
                let seals = ConcurrentQueue<string>()

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            model = fun s -> if s.model = "worker" then worker.Adapter else parentModel
                            worktrees.acquire = fun id dir lease ct -> acquireWorktree store id dir (Some lease) ct
                            worktrees.seal =
                                fun wt _ ->
                                    task {
                                        seals.Enqueue wt.id
                                        sealing.TrySetResult() |> ignore
                                        do! releaseSeal.Task
                                        return Ok { clean = false; diffSummary = None }
                                    }
                        })

                let parent = createdIn f (settings PermissionMode.Bypass)

                worker.ReplyAsync(fun _ ct ->
                    task {
                        do! finishFirst.Task.WaitAsync ct
                        return turn "first report" []
                    })

                worker.Reply(fun _ -> turn "discarded report" [])

                let discardedReports () =
                    f.store.Log parent.id
                    |> List.filter (fun row ->
                        match row.message.body with
                        | MessageBody.Input(Source.Peer _, [ Part.Text "discarded report" ]) -> true
                        | _ -> false)

                try
                    invoke
                        f
                        parent
                        [
                            call
                                "spawn"
                                "agent_spawn"
                                """{"prompt":"work","model":"worker","workspace":"worktree","auto_close":true,"wait":true}"""
                        ]

                    do!
                        eventually
                            (fun () -> worker.Requests.Length = 1 && not (f.host.IsStepping parent.id))
                            "spawn settled"

                    let child = f.store.DirectChildren parent.id |> List.exactlyOne
                    let kept = (f.store.Session parent.id).Value.head

                    invoke
                        f
                        parent
                        [
                            call
                                "send"
                                "agent_send"
                                (J.objectText
                                    [
                                        "message", J.text "follow up"
                                        "session", J.text (sessionText child.id)
                                        "wait", J.boolean true
                                    ])
                        ]

                    do!
                        eventually
                            (fun () ->
                                f.store.HasQueued(child.id, requiringStep = true)
                                && not (f.host.IsStepping parent.id))
                            "follow-up queued"

                    finishFirst.SetResult()
                    do! sealing.Task.WaitAsync within
                    do! eventually (fun () -> not (f.host.IsStepping parent.id)) "first report settled"
                    Expect.isTrue (f.store.Session child.id).Value.closed "auto-close preceded rewind"
                    let! rewound = f.host.Rewind(parent.id, kept)
                    rewound |> Result.defaultWith failtest
                    f.store.RecoverPrivateChildren(f.config.clock ())
                    Expect.isEmpty (discardedReports ()) "startup recovery skips the abandoned answer"
                finally
                    finishFirst.TrySetResult() |> ignore
                    releaseSeal.TrySetResult() |> ignore

                do! settle f
                Expect.hasLength seals 1 "rewind did not restart the seal"
                Expect.isEmpty (discardedReports ()) "post-seal delivery skips the abandoned answer"
            }

        for sealFails in [ false; true ] do
            testCaseTask $"a sibling cannot expose an auto-closing writer's report during seal (failure=%b{sealFails})"
            <| fun () ->
                task {
                    let sealing, releaseSeal, releaseReader = signal (), signal (), signal ()
                    let writer, reader, parentModel = FakeModel(), FakeModel(), FakeModel()

                    use f =
                        fixtureWithStore (fun store c ->
                            { c with
                                model =
                                    fun s ->
                                        match s.model with
                                        | "writer" -> writer.Adapter
                                        | "reader" -> reader.Adapter
                                        | _ -> parentModel.Adapter
                                worktrees.acquire = fun id dir lease ct -> acquireWorktree store id dir (Some lease) ct
                                worktrees.seal =
                                    fun _ _ ->
                                        task {
                                            sealing.TrySetResult() |> ignore
                                            do! releaseSeal.Task

                                            return
                                                if sealFails then
                                                    Error "seal failed"
                                                else
                                                    Ok
                                                        {
                                                            clean = false
                                                            diffSummary = Some "changed"
                                                        }
                                        }
                                worktrees.apply = fun _ _ _ -> Task.FromResult(Ok "applied")
                            })

                    let parent = createdIn f (settings PermissionMode.Bypass)

                    parentModel.Reply(fun _ ->
                        turn
                            ""
                            [
                                call
                                    "a"
                                    "agent_spawn"
                                    """{"prompt":"A","model":"writer","workspace":"worktree","auto_close":true,"wait":true}"""
                                call
                                    "b"
                                    "agent_spawn"
                                    """{"prompt":"B","model":"reader","workspace":"readonly","wait":true}"""
                            ])

                    let reports (messages: Message list) =
                        messages
                        |> List.choose (fun m ->
                            match m.body with
                            | MessageBody.Input(Source.Peer(PeerOrigin.Session sid), parts) ->
                                Some(sid, Part.text parts)
                            | _ -> None)

                    parentModel.Reply(fun _ -> turn "read B" [])

                    parentModel.Reply(fun req ->
                        let writerId =
                            reports req.messages
                            |> List.pick (fun (sid, text) -> if text = "A done" then Some(sessionText sid) else None)

                        if sealFails then
                            turn "read A" []
                        else
                            turn
                                ""
                                [
                                    call
                                        "apply"
                                        "agent_manage"
                                        (J.objectText [ "action", J.text "apply"; "session", J.text writerId ])
                                ])

                    parentModel.Reply(fun _ -> turn "applied A" [])
                    writer.Reply(fun _ -> turn "A done" [])

                    reader.ReplyAsync(fun _ ct ->
                        task {
                            do! releaseReader.Task.WaitAsync ct
                            return turn "B done" []
                        })

                    try
                        send f parent.id "delegate"
                        do! sealing.Task.WaitAsync within
                        releaseReader.SetResult()

                        do!
                            eventually
                                (fun () -> parentModel.Requests.Length >= 2 && not (f.host.IsStepping parent.id))
                                "B woke the parent"

                        Expect.equal
                            (reports parentModel.Requests[1].messages |> List.map snd)
                            [ "B done" ]
                            "only the reader report is visible"
                    finally
                        releaseReader.TrySetResult() |> ignore
                        releaseSeal.TrySetResult() |> ignore

                    do! settle f

                    Expect.equal
                        (reports (f.store.Path parent.id) |> List.map snd)
                        [ "B done"; "A done" ]
                        "saved writer reply arrives once even on seal failure"

                    if not sealFails then
                        Expect.stringContains
                            (outcomeOf f parent "apply" |> historyText)
                            "applied"
                            "apply admitted immediately"
                }

        testCaseTask "print turns delegate non-interactive work through spawn and send without rebinding the child"
        <| fun () ->
            task {
                let worker = FakeModel()
                let parentModel = commandModel ignore

                use f =
                    fixture (fun c ->
                        { c with
                            model =
                                fun settings ->
                                    if settings.model = "worker" then
                                        worker.Adapter
                                    else
                                        parentModel
                        })

                let parent =
                    createdIn
                        f
                        { askSettings with
                            tools = askSettings.tools.Add "fixture_read"
                        }

                let delegateWork id name arguments =
                    task {
                        worker.Reply(fun _ ->
                            turn
                                ""
                                [
                                    call (id + "-ask") "ask_user" """{"question":"Continue?"}"""
                                    call (id + "-read") "fixture_read" "/outside/file"
                                ])

                        worker.Reply(fun _ -> turn "finished" [])

                        f.host.SendWhenIdle(
                            parent.id,
                            Source.User,
                            [ Part.Text(encodeCalls [ call id name arguments ]) ],
                            {
                                id = id
                                digest = id
                                nonInteractive = true
                            },
                            None,
                            None
                        )
                        |> Result.defaultWith failtest
                        |> ignore

                        do! settle f
                        let child = f.store.DirectChildren parent.id |> List.exactlyOne

                        Expect.equal
                            child.settings.escalation
                            EscalationPolicy.Ask
                            "the child's saved policy is unchanged"

                        Expect.contains child.settings.tools "ask_user" "the tool remains selected"
                        Expect.isFalse (f.host.Runtime.HasSuspendedTurn child.id) "the child did not park"
                        let input, _ = f.store.AgentInputs child.id |> List.last
                        Expect.isTrue input.nonInteractive "the attached peer input retains the flag"
                        Expect.isFalse input.queued "the child consumed the input"

                        for suffix in [ "-ask"; "-read" ] do
                            match outcomeOf f child (id + suffix) with
                            | Outcome.Denied reason -> Expect.stringContains reason "Non-interactive" "prompt refused"
                            | other -> failtestf "Expected immediate refusal, got %O" other

                        return child
                    }

                let! child =
                    delegateWork "first" "agent_spawn" """{"prompt":"start","model":"worker","auto_close":false}"""

                let args =
                    J.objectText [ "message", J.text "continue"; "session", J.text (sessionText child.id) ]

                let! _ = delegateWork "second" "agent_send" args
                Expect.hasLength worker.Requests 4 "both delegated turns continued after the denials"

                for request in worker.Requests do
                    let tools = request.tools |> List.map _.name
                    Expect.contains tools "fixture_read" "the read tool is offered"
                    Expect.isFalse (List.contains "ask_user" tools) "no question schema during delegation"

                Expect.equal
                    (f.store.RequireSession parent.id).settings.escalation
                    EscalationPolicy.Ask
                    "parent still interactive"

                worker.Reply(fun _ -> turn "interactive" [])
                send f child.id "follow up"
                do! settle f

                Expect.exists
                    (List.last worker.Requests).tools
                    (fun tool -> tool.name = "ask_user")
                    "interactive tools restored"
            }

        for initial, mode, policy, reason in
            [
                PermissionMode.Default, PermissionMode.Default, EscalationPolicy.Deny, "escalation policy"
                PermissionMode.Bypass, PermissionMode.Default, EscalationPolicy.Auto, "permission mode"
            ] do
            testCaseTask $"agent_send refuses a child with a broader {reason} after parent rebind"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                model = fun _ -> commandModel ignore
                            })

                    let parent = createdIn f (settings initial)
                    invoke f parent [ call "open" "agent_spawn" """{"prompt":"work","auto_close":false}""" ]
                    do! settle f
                    let child = f.store.DirectChildren parent.id |> List.exactlyOne
                    let before = f.store.AgentInputs child.id

                    f.host.Bind(
                        parent.id,
                        fun previous ->
                            Ok
                                { previous with
                                    mode = mode
                                    escalation = policy
                                }
                    )
                    |> Result.defaultWith failtest

                    let args =
                        J.objectText [ "message", J.text "more"; "session", J.text (sessionText child.id) ]

                    invoke f parent [ call "follow" "agent_send" args ]
                    do! settle f

                    match outcomeOf f parent "follow" with
                    | Outcome.Failed error -> Expect.stringContains error reason "the refused dimension is clear"
                    | other -> failtestf "Expected refusal, got %O" other

                    Expect.equal (f.store.AgentInputs child.id) before "no child input was queued"
                }

        for name in [ "agent_spawn"; "agent_send" ] do
            testCaseTask $"an isolated receipt publishes a visible reply before finishing after %s{name}(wait=true)"
            <| fun () ->
                task {
                    let worker = FakeModel()

                    use f =
                        fixture (fun c ->
                            { c with
                                model = fun s -> if s.model = "worker" then worker.Adapter else c.model s
                            })

                    let parent = createdIn f (settings PermissionMode.Bypass)

                    let args =
                        if name = "agent_spawn" then
                            """{"prompt":"wait","model":"worker","wait":true}"""
                        else
                            let child =
                                childOf
                                    f
                                    { parent with
                                        settings =
                                            { parent.settings with
                                                model = "worker"
                                            }
                                    }

                            J.objectText
                                [
                                    "message", J.text "wait"
                                    "session", J.text (sessionText child.id)
                                    "wait", J.boolean true
                                ]

                    let release = signal ()

                    worker.ReplyAsync(fun _ ct ->
                        task {
                            do! release.Task.WaitAsync ct
                            return turn "child done" []
                        })

                    f.model.Reply(fun _ -> turn "" [ call "delegate" name args ])
                    f.model.Reply(fun _ -> turn "visible print answer" [])
                    f.model.Reply(fun _ -> turn "later" [])

                    try
                        let receipt = sendWhenIdle f parent.id "print"
                        let finished = Event.TurnFinished(parent.id, receipt.message.id)

                        do!
                            eventually
                                (fun () -> f.events |> Seq.contains finished)
                                "isolated receipt completed while worker is gated"

                        let before = f.events |> Seq.takeWhile ((<>) finished)

                        Expect.isTrue
                            (before
                             |> Seq.exists (function
                                 | Event.MessageAppended {
                                                             message = {
                                                                           session = sid
                                                                           body = MessageBody.Assistant answer
                                                                       }
                                                         } ->
                                     sid = parent.id
                                     && answer.calls.IsEmpty
                                     && Part.text answer.parts = "visible print answer"
                                 | _ -> false))
                            "print has a visible final assistant message before receipt release"
                    finally
                        release.TrySetResult() |> ignore

                    do! settle f
                }

        for closed in [ false; true ] do
            testCase $"restart closes a finished auto-close writer and reports once (already closed=%b{closed})"
            <| fun () ->
                use f = fixture id
                let root = createdIn f (settings PermissionMode.Bypass)
                let now = f.config.clock ()

                let origin =
                    (f.store.Append(root.id, MessageBody.Notice "delegate", now)).message.id

                let wt =
                    {
                        id = "saved-work"
                        repoRoot = f.directory
                        path = f.directory + "-worktree"
                        baseCommit = "base"
                    }

                f.store.RegisterWorktree(wt, None, now) |> Result.defaultWith failtest
                f.store.ActivateWorktree(wt.id, now) |> Result.defaultWith failtest

                let child =
                    f.store.SeedAgentChild(
                        { root.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        },
                        root.id,
                        origin,
                        "work",
                        now,
                        SpawnContext.Fresh,
                        id = SessionId "auto",
                        autoClose = true
                    )
                    |> Result.defaultWith failtest

                f.store.AttachQueued child.id |> ignore

                f.store.Append(child.id, MessageBody.Assistant(turn "saved answer" []), now)
                |> ignore

                if closed then
                    f.store.CloseSessions([ child.id ], now, reporting = child.id) |> ignore

                let reports () =
                    f.Bodies root.id
                    |> List.filter (function
                        | MessageBody.Input(Source.Peer _, _) -> true
                        | _ -> false)

                Expect.isEmpty (reports ()) "saved answer awaits delivery"

                for _ in 1..2 do
                    use restarted = HostTestSupport.recoverHost (f.store, f.config)

                    Expect.equal
                        (reports ())
                        [
                            MessageBody.Input(Source.Peer(PeerOrigin.Session child.id), [ Part.Text "saved answer" ])
                        ]
                        "one durable report"

                    Expect.isTrue (f.store.Session child.id).Value.closed "recovered writer closed"
                    Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Sealed "candidate ready to apply"
                    Expect.isFalse (restarted.Busy()) "no replay"

        testCaseTask "a failed sibling prevents private wait from yielding"
        <| fun () ->
            task {
                let parent, worker = FakeModel(), FakeModel()

                use f =
                    fixture (fun c ->
                        { c with
                            model =
                                fun s ->
                                    if s.model = "worker" then
                                        worker.Adapter
                                    else
                                        parent.Adapter
                        })

                let root = createdIn f (settings PermissionMode.Bypass)
                let release = signal ()

                parent.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "spawn" "agent_spawn" """{"prompt":"work","model":"worker","wait":true}"""
                            call "bad" "agent_send" """{"session":"missing","message":"work"}"""
                        ])

                parent.Reply(fun _ -> turn "handled failure" [])
                parent.Reply(fun _ -> turn "received report" [])

                worker.ReplyAsync(fun _ ct ->
                    task {
                        do! release.Task.WaitAsync(ct)
                        return turn "child report" []
                    })

                send f root.id "delegate"

                try
                    do! eventually (fun () -> parent.Requests.Length = 2) "parent sees error while child is blocked"

                    Expect.isTrue
                        (hasResult
                            "bad"
                            (function
                            | TaskReply.Finished(Outcome.Failed _) -> true
                            | _ -> false)
                            (parent.Requests[1].messages |> List.map _.body))
                        "failure in next request"
                finally
                    release.TrySetResult() |> ignore

                do! settle f
            }

        testCaseTask "a committed background result is deliverable before its subscriber returns"
        <| fun () ->
            task {
                let publishing = signal ()
                use release = new ManualResetEventSlim()
                let worker = FakeModel()

                use f =
                    fixture (fun c ->
                        { c with
                            model =
                                fun s ->
                                    if s.model = "worker" then
                                        worker.Adapter
                                    else
                                        commandModel ignore
                            publish =
                                fun event ->
                                    c.publish event

                                    match event with
                                    | Event.TaskChanged {
                                                            name = "slow"
                                                            state = TaskState.Done _
                                                        } ->
                                        publishing.TrySetResult() |> ignore

                                        if not (release.Wait within) then
                                            failtest "task publication timed out"
                                    | _ -> ()
                        })

                let parent = createdIn f (settings PermissionMode.Bypass)
                worker.Reply(fun _ -> turn "" [ call "slow" "slow" "{}" ])

                worker.ReplyAsync(fun _ ct ->
                    task {
                        f.release.SetResult()
                        do! publishing.Task.WaitAsync(ct)
                        return turn "started background work" []
                    })

                worker.Reply(fun _ -> turn "used background result" [])

                invoke
                    f
                    parent
                    [
                        call "spawn" "agent_spawn" """{"prompt":"work","model":"worker","wait":true}"""
                    ]

                try
                    do! publishing.Task.WaitAsync within
                    let child = f.store.DirectChildren parent.id |> List.exactlyOne
                    do! eventually (fun () -> not (f.host.IsStepping child.id)) "first answer finished"

                    Expect.contains
                        (f.Bodies child.id)
                        (MessageBody.Assistant(turn "used background result" []))
                        "the committed task report was already available"
                finally
                    release.Set()

                do! settle f
                let child = f.store.DirectChildren parent.id |> List.exactlyOne
                Expect.isTrue child.closed "closed after consuming the notification"

                Expect.contains
                    (f.Bodies parent.id)
                    (MessageBody.Input(Source.Peer(PeerOrigin.Session child.id), [ Part.Text "used background result" ]))
                    "final report delivered"
            }

        for clean in [ true; false ] do
            testCaseTask $"one-shot writer finishes sealing before its parent wakes (clean=%b{clean})"
            <| fun () ->
                task {
                    let sealing, release = signal (), signal ()
                    let observed = ConcurrentQueue<bool * WorktreeState * string option>()
                    let worker = FakeModel()
                    worker.Reply(fun _ -> turn "finished" [])
                    let summary = if clean then None else Some "changed file"

                    use f =
                        fixtureWithStore (fun store c ->
                            let parentModel =
                                commandModel (fun req ->
                                    match (List.last req.messages).body with
                                    | MessageBody.Input(Source.Peer(PeerOrigin.Session child), _) ->
                                        let row = store.ListWorktrees() |> List.exactlyOne

                                        observed.Enqueue(
                                            (store.Session child).Value.closed,
                                            row.state,
                                            row.diffSummary
                                        )
                                    | _ -> ())

                            { c with
                                model = fun s -> if s.model = "worker" then worker.Adapter else parentModel
                                worktrees.acquire = fun id dir lease ct -> acquireWorktree store id dir (Some lease) ct
                                worktrees.seal =
                                    fun _ ct ->
                                        task {
                                            sealing.SetResult()
                                            do! release.Task.WaitAsync(ct)
                                            return Ok { clean = clean; diffSummary = summary }
                                        }
                            })

                    let parent = createdIn f (settings PermissionMode.Bypass)

                    invoke
                        f
                        parent
                        [
                            call
                                "spawn"
                                "agent_spawn"
                                """{"prompt":"work","model":"worker","workspace":"worktree","auto_close":true,"wait":true}"""
                        ]

                    try
                        do! sealing.Task.WaitAsync within

                        Expect.isFalse
                            (f.store.HasQueued(parent.id, requiringStep = true))
                            "no report queued before seal"

                        Expect.isEmpty observed "parent still waiting"
                        Expect.isTrue (f.host.Busy()) "seal continuation is busy"
                        let! idle = f.host.WhenIdle(TimeSpan.Zero)
                        Expect.isFalse idle "idle includes continuation"
                    finally
                        release.TrySetResult() |> ignore

                    do! settle f

                    let expected =
                        if clean then
                            WorktreeState.Reclaimed
                        else
                            WorktreeState.Sealed

                    Expect.equal (List.ofSeq observed) [ true, expected, summary ] "state observed by resumed parent"
                }

        testCaseTask "agent_send waits behind a permission-blocked close and close can retry a failed seal"
        <| fun () ->
            task {
                let mutable attempts = 0

                use f =
                    fixture (fun c ->
                        { c with
                            rules =
                                fun () ->
                                    { Permissions.empty with
                                        ask =
                                            [
                                                {
                                                    tool = "agent_manage"
                                                    pattern = None
                                                }
                                            ]
                                        allow = [ { tool = "agent_send"; pattern = None } ]
                                    }
                            worktrees.seal =
                                fun _ _ ->
                                    attempts <- attempts + 1

                                    Task.FromResult(
                                        if attempts = 1 then
                                            Error "inspection failed"
                                        else
                                            Ok
                                                {
                                                    clean = false
                                                    diffSummary = Some "saved"
                                                }
                                    )
                        })

                let root = createdIn f askSettings

                let wt =
                    acquireWorktree f.store (SessionId "writer") "/repo" None CancellationToken.None
                    |> _.Result
                    |> Result.defaultWith failtest

                let origin =
                    f.store.Append(root.id, MessageBody.Notice "delegate", f.config.clock ()).message.id

                let child =
                    f.store.CreateSession(
                        { root.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        },
                        SessionLineage.Child(root.id, origin),
                        None,
                        f.config.clock ()
                    )
                    |> Result.defaultWith failtest

                let close id =
                    call
                        id
                        "agent_manage"
                        (J.objectText [ "action", J.text "close"; "session", J.text (sessionText child.id) ])

                let follow =
                    call
                        "late"
                        "agent_send"
                        (J.objectText [ "message", J.text "late"; "session", J.text (sessionText child.id) ])

                let approve () =
                    task {
                        do! settle f

                        let prompt =
                            f.store.UnfinishedTasks root.id
                            |> List.find (fun t -> ActiveTaskState.isWaiting t.state)

                        f.host.Answer(prompt.id, true) |> Result.defaultWith failtest
                        do! settle f
                    }

                f.model.Reply(fun _ -> turn "" [ close "close"; follow ])
                f.model.Reply(fun _ -> turn "done" [])
                send f root.id "close"
                do! settle f

                let deferred =
                    f.store.UnfinishedTasks root.id |> List.find (fun t -> t.name = "agent_send")

                Expect.equal deferred.state ActiveTaskState.Approved "authorized send deferred"
                Expect.isEmpty (f.store.Log child.id) "send has not run"
                do! approve ()
                Expect.isTrue (f.store.Session child.id).Value.closed "close committed"

                Expect.contains
                    (f.Bodies root.id)
                    (MessageBody.Result(
                        "close",
                        TaskReply.Finished(
                            Outcome.Failed
                                "The child Session was closed, but worktree sealing failed: inspection failed"
                        )
                    ))
                    "partial success reported"

                Expect.contains
                    (f.Bodies root.id)
                    (MessageBody.Result("late", TaskReply.Finished(Outcome.Failed "No open child Session has that ID.")))
                    "send ran after close"

                f.model.Reply(fun _ -> turn "" [ close "retry" ])
                f.model.Reply(fun _ -> turn "done" [])
                send f root.id "retry"
                do! approve ()

                let receipt =
                    f.Bodies root.id
                    |> List.pick (function
                        | MessageBody.Result("retry", TaskReply.Finished(Outcome.Returned [ Part.Text text ])) ->
                            Some(System.Text.Json.JsonElement.Parse text)
                        | _ -> None)

                Expect.equal
                    (receipt.GetProperty("worktree_state").GetString(), receipt.GetProperty("diff_summary").GetString())
                    ("sealed", "saved")
                    "settled retry receipt"
            }

        testCase "startup settles an attached follow-up queued before the previous child answer"
        <| fun () ->
            use f = fixture id
            let root = createdIn f (settings PermissionMode.Bypass)
            let now = f.config.clock ()
            let origin = f.store.Append(root.id, MessageBody.Notice "delegate", now).message.id

            let child =
                f.store.SeedAgentChild(root.settings, root.id, origin, "round 1", now, SpawnContext.Fresh)
                |> Result.defaultWith failtest

            f.store.AttachQueued child.id |> List.exactlyOne |> ignore

            let follow =
                f.store.QueueFromAgent(
                    TaskId(System.Guid.NewGuid().ToString("N")),
                    child.id,
                    origin,
                    root.id,
                    "round 2",
                    now
                )
                |> Result.defaultWith failtest

            let answer =
                f.store.Append(child.id, MessageBody.Assistant(turn "answer-1" []), now)

            Expect.equal (follow.sequence, answer.sequence) (3L, 4L) "follow-up inserted before the answer"
            Expect.equal (f.store.DeliverChildReport(child.id, now)) (Some root.id) "first answer reported"
            f.store.AttachQueued root.id |> List.exactlyOne |> ignore
            let attached = f.store.AttachQueued child.id |> List.exactlyOne

            Expect.equal
                (attached.message.id, attached.message.parent)
                (follow.message.id, Some answer.message.id)
                "follow-up attached after the answer"

            f.CloseStore()

            let restart () =
                use store = Store.Open f.directory
                use host = recoverHost (store, f.config)
                let head = (store.Head child.id).Value
                Expect.equal head.parent (Some follow.message.id) "settled the attached follow-up"

                Expect.equal
                    head.body
                    (MessageBody.Notice "The host stopped before this child turn finished.")
                    "child interruption"

                let reports =
                    store.Path root.id
                    |> List.choose (fun message ->
                        match message.body with
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session id), parts) when id = child.id ->
                            Some(Part.text parts)
                        | _ -> None)

                match reports with
                | [ "answer-1"; interruption ] ->
                    Expect.stringContains interruption "final answer is unknown" "parent interruption"
                | other -> failtestf "Expected the answer and one interruption report, got %O" other

                store.Log root.id, store.Log child.id

            let recovered = restart ()
            Expect.equal (restart ()) recovered "second startup adds no messages"

        testCase "startup delivers saved sibling answers and interruptions exactly once"
        <| fun () ->
            for reported, saved in
                [
                    false, MessageBody.Assistant(turn "saved" [])
                    false, MessageBody.Notice "saved"
                    true, MessageBody.Assistant(turn "saved" [])
                ] do
                use f = fixture id
                let root = createdIn f (settings PermissionMode.Bypass)
                let parent = childOf f root
                let child = childOf f root
                let now = f.config.clock ()
                f.store.Append(parent.id, saved, now) |> ignore

                if reported then
                    Expect.equal (f.store.DeliverChildReport(parent.id, now)) (Some root.id) "already delivered"
                    f.store.AttachQueued root.id |> ignore

                f.store.Queue(child.id, MessageBody.Input(Source.User, [ Part.Text "unfinished" ]), now)
                |> ignore

                let restart () =
                    use restarted = HostTestSupport.recoverHost (f.store, f.config)
                    Expect.isFalse (restarted.Busy()) "no model replay"

                restart ()

                let reports id =
                    f.Bodies id
                    |> List.choose (function
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session id), parts) -> Some(id, parts)
                        | _ -> None)

                Expect.equal
                    (reports root.id |> List.filter (fst >> (=) parent.id))
                    [ parent.id, [ Part.Text "saved" ] ]
                    "original terminal head reported exactly"

                let _, parts =
                    reports root.id |> List.filter (fst >> (=) child.id) |> List.exactlyOne

                Expect.stringContains (Part.text parts) "final answer is unknown" "interruption report"

                let logs () =
                    [ root.id; parent.id; child.id ] |> List.map f.store.Log

                let before = logs ()
                restart ()
                Expect.equal (logs ()) before "no second-restart messages"

        testCase "startup settles private turns once and skips detached parent branches"
        <| fun () ->
            use f = fixture id
            let root = createdIn f (settings PermissionMode.Bypass)

            let branch =
                f.store.Append(root.id, MessageBody.Notice "origin", f.config.clock ()).message.id

            let child = childOf f root

            let interrupted parent origin prompt =
                f.store.SeedAgentChild(child.settings, parent, origin, prompt, f.config.clock (), SpawnContext.Fresh)
                |> Result.defaultWith failtest

            f.store.Queue(
                child.id,
                MessageBody.Input(Source.User, [ Part.Text "unfinished parent work" ]),
                f.config.clock ()
            )
            |> ignore

            let sibling = interrupted root.id branch "queued first prompt"
            let follow = interrupted root.id branch "first turn"
            f.store.AttachQueued follow.id |> ignore

            f.store.Append(follow.id, MessageBody.Assistant(turn "first answer" []), f.config.clock ())
            |> ignore

            f.store.QueueFromAgent(
                TaskId(System.Guid.NewGuid().ToString("N")),
                follow.id,
                branch,
                root.id,
                "attached second prompt",
                f.config.clock ()
            )
            |> ignore

            f.store.AttachQueued follow.id |> ignore

            let abandonedOrigin =
                f.store.Append(root.id, MessageBody.Notice "abandoned", f.config.clock ()).message.id

            let stale = interrupted root.id abandonedOrigin "stale first turn"
            f.store.MoveHead(root.id, Some branch) |> ignore
            let ids = [ root.id; child.id; sibling.id; follow.id; stale.id ]
            let snapshot () = ids |> List.map f.store.Log

            let restart () =
                use host = HostTestSupport.recoverHost (f.store, f.config)
                Expect.isFalse (host.Busy()) "no private model turn starts"

            restart ()

            for id in ids.Tail do
                Expect.equal
                    (f.store.Head id).Value.body
                    (MessageBody.Notice "The host stopped before this child turn finished.")
                    "settled child head"

                Expect.isFalse (f.store.HasQueued id) "empty queue"

            let reports id =
                f.Bodies id
                |> List.choose (function
                    | MessageBody.Input(Source.Peer(PeerOrigin.Session source), _) -> Some source
                    | _ -> None)

            Expect.equal
                (reports root.id |> List.sort)
                (List.sort [ child.id; sibling.id; follow.id; follow.id ])
                "the saved answer and the next interrupted request have distinct reports"

            Expect.contains
                (f.Bodies sibling.id)
                (MessageBody.Input(Source.Peer(PeerOrigin.Session root.id), [ Part.Text "queued first prompt" ]))
                "queued input preserved"

            let before = snapshot ()
            restart ()
            Expect.equal (snapshot ()) before "no additional messages or notices"
    ]
