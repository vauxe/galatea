module internal Galatea.Agent.HostGroupsTests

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

let groupTests =
    let id = GroupId "team"
    let sid = SessionId

    let memberSettings =
        { settings PermissionMode.Bypass with
            tools = Host.BuiltInTools |> List.map _.name |> Set.ofList
        }

    let create (f: Fixture) entries =
        f.host.CreateGroup(
            id,
            "Team",
            entries
            |> List.map (fun (handle, lead) ->
                GroupMemberEdit.Add(GroupMemberSession.Create(sid handle, memberSettings), handle, lead))
        )
        |> Result.defaultWith failtest

    let edit changes =
        {
            title = None
            archived = None
            clearCoordinator = false
            members = changes
        }

    let post (f: Fixture) message dispatch =
        f.host.PostGroupMessage(id, message, dispatch) |> Result.defaultWith failtest

    let history (f: Fixture) = f.host.GroupHistory(id, 0L, 100)

    let gate () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let serial names =
        GroupDispatch.Handles(names, GroupOrder.Serial)

    let one name =
        GroupDispatch.Handles([ name ], GroupOrder.Parallel)

    [
        testCaseTask "archiving or deleting a Group revokes its attached turn through the same transition"
        <| fun () ->
            task {
                for delete in [ false; true ] do
                    let waiting =
                        TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

                    use f = fixture (fun config -> config)

                    create f [ "lead", true ] |> ignore

                    f.model.ReplyAsync(fun _ cancellation ->
                        task {
                            waiting.SetResult cancellation
                            do! Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                            return failtest "revoked Group turn must be cancelled"
                        })

                    post f "start" (one "lead") |> ignore
                    let! cancellation = waiting.Task.WaitAsync within
                    Expect.isTrue (f.host.IsGroupTurnActive(sid "lead")) "the wake is attached"

                    if delete then
                        f.host.DeleteGroup id |> Result.defaultWith failtest
                    else
                        f.host.EditGroup(id, { edit [] with archived = Some true })
                        |> Result.defaultWith failtest
                        |> ignore

                    Expect.isNone (f.host.Runtime.GroupTurn(sid "lead")) "roster write removed the in-memory turn"
                    Expect.isTrue cancellation.IsCancellationRequested "the revoked worker cannot publish a reply"
                    Expect.isEmpty (f.store.GroupPendingWakes id) "the durable wake was revoked"
                    do! settle f
            }

        testCaseTask "failed wake probing parks its pending wake until another explicit post"
        <| fun () ->
            task {
                let mutable probes = 0
                let mutable broken = true

                let probe _ _ _ =
                    Interlocked.Increment(&probes) |> ignore

                    if broken then
                        raise (IOException "wake probe failed")

                    Task.FromResult Set.empty

                use f =
                    fixture (fun c ->
                        { c with
                            worktrees.readableWakeTrees = Some probe
                        })

                create f [ "lead", true ] |> ignore
                post f "first" (one "lead") |> ignore
                let! parked = f.host.WhenIdle(TimeSpan.FromSeconds 2.)
                Expect.isTrue parked "the failed step releases its worker"
                Expect.equal probes 1 "the ready wake is not automatically queued again"

                let notices =
                    f.Bodies(sid "lead")
                    |> List.choose (function
                        | MessageBody.Notice msg -> Some msg
                        | _ -> None)

                Expect.hasLength notices 1 "one diagnostic for one failure"
                Expect.stringContains notices.Head "wake probe failed" "probe diagnostic"
                Expect.isNonEmpty (f.host.GroupPendingWakes id) "the wake remains recoverable"
                broken <- false
                f.model.Reply(fun _ -> turn "recovered" [])
                post f "retry" (one "lead") |> ignore
                do! settle f
                Expect.isEmpty (f.host.GroupPendingWakes id) "explicit post resumes delivery"
            }

        testCaseTask "bounded agent relay preserves posts and resets on human posts and Continue"
        <| fun () ->
            task {
                use f = fixture (fun c -> { c with maxGroupAutoHops = Some 1 })
                create f [ "lead", true; "peer", false ] |> ignore

                let notice =
                    "Automatic Group relay paused after 1 consecutive agent hops. Post a message or use Continue to resume."

                for round in 1..3 do
                    let before = (history f).Length

                    let relay id text targets wait =
                        call
                            id
                            "group_post"
                            (J.objectText
                                [
                                    "message", J.text text
                                    "wait", J.boolean wait
                                    "wake", J.items J.text targets
                                ])

                    f.model.Reply(fun _ ->
                        turn
                            ""
                            [
                                relay "note" "note before relay" [] false
                                relay "forward" "first hop" [ "peer" ] true
                            ])

                    f.model.Reply(fun _ ->
                        turn
                            ""
                            [
                                relay "blocked" "finished peer work" [ "lead" ] false
                                relay "done" "note after limit" [] true
                            ])

                    let human =
                        if round = 3 then
                            f.host.ContinueGroup id |> Result.defaultWith failtest
                            []
                        else
                            post f "human" GroupDispatch.Coordinator |> ignore
                            [ "human" ]

                    do! settle f
                    let rows = history f |> List.skip before

                    Expect.equal
                        (rows |> List.map _.content)
                        (human
                         @ [
                             "note before relay"
                             "first hop"
                             "finished peer work"
                             notice
                             "note after limit"
                         ])
                        "limit suppresses only the requested wakes"

                    let pause = rows |> List.find (fun row -> row.content = notice)
                    Expect.equal pause.senderKind GroupActorKind.System "system notice"

                    Expect.equal
                        (f.events
                         |> Seq.choose (function
                             | Event.GroupMessage row -> Some row
                             | _ -> None)
                         |> Seq.skip before
                         |> Seq.toList)
                        rows
                        "published both messages in order"

                    Expect.isEmpty (f.host.GroupPendingWakes id) "no residual peer wake"
                    Expect.equal f.model.Requests.Length (round * 2) "one hop until next human intervention"
            }

        testCaseTask "a serial Group turn refuses both private waits and delivers the remaining chain"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "lead", true; "peer", false ] |> ignore
                let lead = (f.store.Session(sid "lead")).Value
                let child = childOf f lead

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "spawn" "agent_spawn" """{"prompt":"private","wait":true}"""
                            call
                                "send"
                                "agent_send"
                                (J.objectText
                                    [
                                        "message", J.text "private"
                                        "session", J.text (sessionText child.id)
                                        "wait", J.boolean true
                                    ])
                        ])

                f.model.Reply(fun _ -> turn "lead finished" [])
                f.model.Reply(fun _ -> turn "peer finished" [])
                post f "start" (serial [ "lead"; "peer" ]) |> ignore
                do! settle f

                for callId in [ "spawn"; "send" ] do
                    Expect.equal
                        (outcomeOf f lead callId)
                        (Outcome.Failed
                            "wait=true on agent_spawn or agent_send is unavailable during a Group turn; finish the Group turn or call group_post(wait=true).")
                        "clear refusal"

                Expect.equal (f.store.DirectChildren lead.id |> List.map _.id) [ child.id ] "no extra spawn"
                Expect.isEmpty (f.store.Log child.id) "no private send"

                Expect.equal
                    (history f
                     |> List.filter (fun m -> m.senderKind = GroupActorKind.Agent)
                     |> List.map _.content)
                    [ "lead finished"; "peer finished" ]
                    "serial successor answered"
            }

        testCase "Group roster management has no built-in tool"
        <| fun () ->
            Expect.isFalse (Host.BuiltInTools |> List.exists (fun spec -> spec.name = "group_manage")) "removed tool"

        testCaseTask "Group membership controls offered tools, execution and frozen instructions for an empty profile"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            instructions = fun key -> String.concat "," key.offeredTools
                        })

                let root =
                    createdIn
                        f
                        { memberSettings with
                            tools = Set.empty
                        }

                let tools sid expected frozen =
                    let preview = f.host.PreviewRequest(sid).Value
                    Expect.equal (preview.request.tools |> List.map _.name |> Set.ofList) (Set.ofList expected) "schema"

                    Expect.equal
                        preview.request.instructions
                        (expected |> List.sort |> String.concat ",")
                        "system prompt"

                    Expect.equal preview.frozen frozen "rendered prefix cache"

                    Expect.equal
                        (f.host.ContextBreakdown(sid).Value.anchoredToReported)
                        frozen
                        "/context provider anchor"

                let freeze dispatch =
                    task {
                        f.model.Reply(fun _ -> turn "ok" [])
                        dispatch ()
                        do! settle f
                    }

                let attach =
                    GroupMemberEdit.Add(GroupMemberSession.Existing root.id, "member", false)

                let peerTools = [ "group_post"; "group_read" ]
                do! freeze (fun () -> send f root.id "before")
                tools root.id [] true

                let peer = createdIn f root.settings

                let attachPeer =
                    GroupMemberEdit.Add(GroupMemberSession.Existing peer.id, "peer", false)

                f.host.CreateGroup(id, "Team", [ attach; attachPeer ])
                |> Result.defaultWith failtest
                |> ignore

                tools root.id peerTools false
                f.model.Reply(fun _ -> turn "" [ call "read" "group_read" "{}" ])
                do! freeze (fun () -> post f "read" (one "member") |> ignore)

                match (f.store.Tasks root.id |> List.find (fun t -> t.callId = "read")).state with
                | TaskState.Done(Outcome.Returned _) -> ()
                | other -> failtestf "membership must authorize group_read: %O" other

                tools root.id peerTools true

                let change edit =
                    f.host.EditGroup(id, edit) |> Result.defaultWith failtest |> ignore

                do! freeze (fun () -> post f "peer turn" (one "peer") |> ignore)
                tools peer.id peerTools true

                change (
                    edit
                        [
                            GroupMemberEdit.SetCoordinator root.id
                            GroupMemberEdit.SetMuted(peer.id, true)
                        ]
                )

                tools peer.id [] false
                tools root.id peerTools true
                do! freeze (fun () -> post f "lead" (one "member") |> ignore)
                let child = childOf f root

                for disable, enable in
                    [
                        edit [ GroupMemberEdit.SetMuted(root.id, true) ],
                        edit [ GroupMemberEdit.SetMuted(root.id, false) ]
                        { edit [] with archived = Some true }, { edit [] with archived = Some false }
                    ] do
                    change disable
                    tools root.id [] false
                    f.model.Reply(fun _ -> turn "private report" [])
                    do! freeze (fun () -> send f child.id "report")
                    tools root.id [] true
                    change enable
                    tools root.id peerTools false
                    do! freeze (fun () -> post f "lead again" (one "member") |> ignore)

                change { edit [] with clearCoordinator = true }
                tools root.id peerTools true
                do! freeze (fun () -> post f "peer" (one "member") |> ignore)
                change (edit [ GroupMemberEdit.Remove root.id ])
                tools root.id [] false
                do! freeze (fun () -> send f root.id "private")
                change (edit [ attach ])
                tools root.id peerTools false
                do! freeze (fun () -> post f "again" (one "member") |> ignore)
                f.host.DeleteGroup id |> Result.defaultWith failtest
                tools root.id [] false
            }
        testCaseTask "membership requires a quiescent Root and excludes all private input until detached"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                let root = createdIn f memberSettings
                let child = childOf f root

                let attach target =
                    f.host.CreateGroup(
                        id,
                        "Team",
                        [ GroupMemberEdit.Add(GroupMemberSession.Existing target, "lead", true) ]
                    )

                Expect.isError (attach child.id) "children cannot be attached"

                let outstanding =
                    f.store.CreateTask(
                        root.id,
                        call "pending" "probe" "{}",
                        (TaskState.Active ActiveTaskState.Running),
                        (f.store.Session root.id).Value.head.Value
                    )

                Expect.isError (attach root.id) "unfinished background task on a non-stepping root"

                f.store.SetTaskState(outstanding.id, TaskState.Done Outcome.Cancelled, f.config.clock ())
                |> ignore

                f.host.SendContext(root.id, Source.System "queued", [ Part.Text "pending" ])
                |> Result.defaultWith failtest
                |> ignore

                Expect.isError (attach root.id) "pending context"
                f.store.AttachQueued root.id |> ignore
                let entered, release = gate (), gate ()

                f.model.ReplyAsync(fun _ _ ->
                    task {
                        entered.SetResult()
                        do! release.Task
                        return turn "ok" []
                    })

                send f root.id "run"
                do! entered.Task.WaitAsync within
                Expect.isError (attach root.id) "stepping"
                release.SetResult()
                do! settle f
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"Ready?"}""" ])
                send f root.id "ask"
                do! settle f
                Expect.isError (attach root.id) "suspended"
                let ask = f.store.UnfinishedTasks root.id |> List.exactlyOne
                f.model.Reply(fun _ -> turn "ok" [])
                f.host.Respond(ask.id, "yes") |> Result.defaultWith failtest
                do! settle f
                attach root.id |> Result.defaultWith failtest |> ignore

                Expect.isError
                    (f.host.CreateGroup(
                        GroupId "other",
                        "Other",
                        [ GroupMemberEdit.Add(GroupMemberSession.Existing root.id, "again", false) ]
                    ))
                    "one Group"

                let error = Error "This Session belongs to a Group; post in the Group instead."
                let! side = f.host.SideQuestion(root.id, "private?", CancellationToken.None)
                Expect.equal side error "private side question"
                Expect.equal (f.host.Send(root.id, [ Part.Text "private" ])) error "Send"
                Expect.equal (f.host.SendContext(root.id, Source.System "private", [])) error "context"

                Expect.equal
                    (f.host.SendWhenIdle(
                        root.id,
                        Source.User,
                        [],
                        { id = "p"; digest = "p" },
                        None,
                        (None: int64 option)
                    ))
                    error
                    "print"

                f.host.EditGroup(id, edit [ GroupMemberEdit.Remove root.id ])
                |> Result.defaultWith failtest
                |> ignore

                f.model.Reply(fun _ -> turn "private" [])
                send f root.id "standalone"
                do! settle f
            }
        testCaseTask
            "flat or coordinated dispatch preserves target order, refuses unavailable targets and rotates Continue"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "b", false; "a", true; "c", false ] |> ignore

                f.model.Reply(fun req ->
                    Expect.stringContains
                        (Loop.textOf (
                            match (List.last req.messages).body with
                            | MessageBody.Input(_, p) -> p
                            | _ -> []
                        ))
                        "Continue the conversation."
                        "empty board cue"

                    turn "first" [])

                f.host.ContinueGroup id |> Result.defaultWith failtest
                do! settle f
                f.model.Reply(fun _ -> turn "second" [])
                f.host.ContinueGroup id |> Result.defaultWith failtest
                do! settle f
                f.model.Reply(fun _ -> turn "third" [])
                f.host.ContinueGroup id |> Result.defaultWith failtest
                do! settle f
                f.model.Reply(fun _ -> turn "wrap" [])
                f.host.ContinueGroup id |> Result.defaultWith failtest
                do! settle f
                Expect.equal (history f |> List.map _.handle) [ "b"; "a"; "c"; "b" ] "position order wraps"

                f.host.EditGroup(id, edit [ GroupMemberEdit.SetMuted(sid "a", true) ])
                |> Result.defaultWith failtest
                |> ignore

                Expect.isError (f.host.PostGroupMessage(id, "@lead", GroupDispatch.Coordinator)) "muted coordinator"
                Expect.isError (f.host.PostGroupMessage(id, "named", serial [ "c"; "A" ])) "muted named member"

                f.host.EditGroup(id, edit [ GroupMemberEdit.SetMuted(sid "a", false) ])
                |> Result.defaultWith failtest
                |> ignore

                f.host.Close(sid "a")
                Expect.isError (f.host.PostGroupMessage(id, "@lead", GroupDispatch.Coordinator)) "closed coordinator"

                f.host.EditGroup(id, { edit [] with clearCoordinator = true })
                |> Result.defaultWith failtest
                |> ignore

                Expect.isError (f.host.PostGroupMessage(id, "missing", GroupDispatch.Coordinator)) "flat group"
                let client = "retry"
                f.model.Reply(fun _ -> turn "c" [])
                f.model.Reply(fun _ -> turn "b" [])

                let dispatch names =
                    f.host.PostGroupMessage(id, "ordered", serial names, client)

                let first = dispatch [ "@C"; "b"; "c" ]
                Expect.isOk first "handles"
                Expect.equal (dispatch [ "c"; "@B" ]) first "normalized replay"
                Expect.isError (dispatch [ "b"; "c" ]) "serial order changes the digest"
                do! settle f
                Expect.equal (history f |> List.skip 4 |> List.map _.handle) [ "You"; "c"; "b" ] "serial order"

                for _ in 1..2 do
                    f.model.Reply(fun _ -> turn "parallel" [])

                post f "all" (GroupDispatch.All GroupOrder.Parallel) |> ignore
                do! settle f

                Expect.equal
                    (history f
                     |> List.filter (fun r -> r.content = "parallel")
                     |> List.map _.handle
                     |> Set.ofList)
                    (set [ "c"; "b" ])
                    "all eligible"

                post f "note" GroupDispatch.NoteOnly |> ignore
                Expect.isEmpty (f.host.GroupPendingWakes id) "note only"
            }
        testCase "invalid handles cannot be added to a Group"
        <| fun () ->
            use f = fixture (fun c -> c)
            create f [ "lead", true ] |> ignore

            for handle in [ "aLl"; "bad.name"; "ends\n" ] do
                Expect.isError
                    (f.store.EditGroup(
                        id,
                        edit
                            [
                                GroupMemberEdit.Add(GroupMemberSession.Create(sid "bad", memberSettings), handle, false)
                            ],
                        f.config.clock ()
                    ))
                    "store rejects invalid handle"
        for order in [ GroupOrder.Parallel; GroupOrder.Serial ] do
            testCaseTask $"target #65 reaches the model after 64 silent notes ({order})"
            <| fun () ->
                task {
                    use f = fixture (fun c -> c)
                    create f [ "reader", false ] |> ignore

                    for i in 1..64 do
                        post f (string i) GroupDispatch.NoteOnly |> ignore

                    f.model.Reply(fun _ -> turn "seen" [])
                    post f "targeted" (GroupDispatch.Handles([ "reader" ], order)) |> ignore
                    do! settle f
                    let request = List.exactlyOne f.model.Requests

                    match (List.last request.messages).body with
                    | MessageBody.Input(_, [ Part.Text text ]) ->
                        Expect.stringContains text "[#65] @You: targeted" "the model saw its triggering post"

                        Expect.stringContains
                            text
                            "[Unread messages #1..#1 omitted; use group_read(after=0) to inspect.]"
                            "omission cursor"
                    | other -> failtestf "Unexpected input %O" other

                    Expect.equal (f.store.GroupMember(sid "reader")).Value.deliveredSeq 65L "actual delivery watermark"
                    Expect.isEmpty (f.host.GroupPendingWakes id) "completed wake"
                }
        for terminalYield in [ true; false ] do
            let name =
                if terminalYield then
                    "a note-only terminal yield survives restart at tool-result commit"
                else
                    "a natural Group reply and successor survive restart at assistant commit"

            testCaseTask name
            <| fun () ->
                task {
                    let restartDir storeDir = Path.Combine(storeDir, "restart")

                    use f =
                        fixtureWithStore (fun store c ->
                            { c with
                                publish =
                                    fun event ->
                                        c.publish event

                                        let committed =
                                            match event with
                                            | Event.MessageAppended {
                                                                        message = {
                                                                                      body = MessageBody.Result("yield",
                                                                                                                _)
                                                                                  }
                                                                    } -> terminalYield
                                            | Event.MessageAppended {
                                                                        message = {
                                                                                      session = session
                                                                                      body = MessageBody.Assistant _
                                                                                  }
                                                                    } -> not terminalYield && session = sid "first"
                                            | _ -> false

                                        if committed then
                                            let copy = Directory.CreateDirectory(restartDir store.Directory)

                                            use source =
                                                new SqliteConnection(
                                                    "Data Source="
                                                    + Path.Combine(store.Directory, "galatea.sqlite")
                                                    + ";Pooling=False"
                                                )

                                            use target =
                                                new SqliteConnection(
                                                    "Data Source="
                                                    + Path.Combine(copy.FullName, "galatea.sqlite")
                                                    + ";Pooling=False"
                                                )

                                            source.Open()
                                            target.Open()
                                            source.BackupDatabase target
                            })

                    create f [ "first", false; "next", false ] |> ignore

                    f.model.Reply(fun _ ->
                        if terminalYield then
                            turn "" [ call "yield" "group_post" """{"message":"handoff","wait":true}""" ]
                        else
                            turn "handoff" [])

                    f.model.Reply(fun _ -> turn "next reply" [])
                    post f "start" (serial [ "first"; "next" ]) |> ignore
                    do! settle f
                    Expect.hasLength f.model.Requests 2 "first turn advances the serial successor"
                    use store = Store.Open(restartDir f.directory)
                    let pending = store.GroupPendingWakes id |> List.exactlyOne

                    Expect.equal
                        (pending.sessionId, pending.triggerSeq, pending.attachedSeq)
                        (sid "next", 2L, None)
                        "atomic handoff"

                    let model = FakeModel()
                    model.Reply(fun _ -> turn "recovered reply" [])

                    use restarted =
                        Host.Start(store, HostConfig.defaults store (fun _ -> model.Adapter) [])

                    let! idle = restarted.WhenIdle within
                    Expect.isTrue idle "successor finished"

                    Expect.equal
                        (store.GroupHistory(id, 0L, 10) |> List.map _.content)
                        [ "start"; "handoff"; "recovered reply" ]
                        "no replay or recovery cancellation"
                }
        testCaseTask "queued task work alternates with group wakes and cannot publish or settle a serial turn"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "a", false; "b", false ] |> ignore
                let entered, release = gate (), gate ()

                f.model.ReplyAsync(fun _ _ ->
                    task {
                        entered.SetResult()
                        do! release.Task
                        return turn "first" []
                    })

                post f "first wake" (one "a") |> ignore
                do! entered.Task.WaitAsync within

                f.store.Queue(
                    sid "a",
                    MessageBody.Input(Source.Task(TaskId "task"), [ Part.Text "private report" ]),
                    f.config.clock ()
                )
                |> Result.defaultWith failtest
                |> ignore

                let inspect privateTurn (req: ModelRequest) =
                    let live = f.host.GroupPendingWakes id
                    Expect.equal (f.host.IsGroupTurnActive(sid "a")) (not privateTurn) "destination"

                    if privateTurn then
                        Expect.equal live.Length 2 "private turn leaves serial rows pending"

                        Expect.equal
                            (List.last req.messages).body
                            (MessageBody.Input(Source.Task(TaskId "task"), [ Part.Text "private report" ]))
                            "ordinary work is served first"

                f.model.Reply(fun req ->
                    inspect true req
                    turn "private reply" [])

                f.model.Reply(fun req ->
                    inspect false req
                    turn "serial a" [])

                f.model.Reply(fun _ -> turn "serial b" [])
                post f "later" (serial [ "a"; "b" ]) |> ignore
                release.SetResult()
                do! settle f

                Expect.equal
                    (history f
                     |> List.filter (fun m -> m.senderKind = GroupActorKind.Agent)
                     |> List.map _.content)
                    [ "first"; "serial a"; "serial b" ]
                    "only wake owners publish"

                Expect.hasLength f.model.Requests 4 "new wake arriving during the first turn survived"
            }
        testCaseTask
            "a failed post leaves natural auto-post enabled and a successful post suppresses later deltas and final"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "a", false ] |> ignore
                f.model.Reply(fun _ -> turn "" [ call "bad" "group_post" """{"message":"bad","wake":["missing"]}""" ])
                f.model.Reply(fun _ -> turn "fallback" [])
                post f "one" (one "a") |> ignore
                do! settle f
                f.model.Reply(fun _ -> turn "" [ call "good" "group_post" """{"message":"explicit"}""" ])
                f.model.Reply(fun _ -> turn "private final" [])
                post f "two" (one "a") |> ignore
                do! settle f

                Expect.equal
                    (history f |> List.map _.content)
                    [ "one"; "fallback"; "two"; "explicit" ]
                    "only successful explicit posts suppress final"

                Expect.equal
                    (f.events
                     |> Seq.filter (function
                         | Event.GroupDelta _ -> true
                         | _ -> false)
                     |> Seq.length)
                    3
                    "deltas stop after success"
            }
        for reason in [ "incomplete"; "interrupt"; "mute"; "remove"; "close"; "budget"; "failure" ] do
            testCaseTask $"%s{reason} cancels serial suffix while an independent parallel wake still runs"
            <| fun () ->
                task {
                    use f = fixture (fun c -> c)
                    create f [ "a", true; "b", false; "c", false ] |> ignore
                    let entered, release = gate (), gate ()

                    if reason = "budget" then
                        f.host.SetBudget(sid "a", Some 0L)
                    elif reason = "failure" then
                        f.model.Fail
                            {
                                kind = ProviderErrorKind.Other
                                message = "failed"
                                started = true
                                retryAfter = None
                            }
                    else
                        f.model.ReplyAsync(fun _ token ->
                            task {
                                entered.SetResult()
                                do! release.Task.WaitAsync token

                                return
                                    { turn "unfinished" [] with
                                        stop = StopReason.OutputLimit
                                    }
                            })

                    post f "serial" (serial [ "a"; "b" ]) |> ignore

                    if reason <> "budget" && reason <> "failure" then
                        do! entered.Task.WaitAsync within
                        let ran = gate ()

                        f.model.Reply(fun _ ->
                            ran.SetResult()
                            turn "independent" [])

                        post f "parallel" (one "c") |> ignore
                        do! ran.Task.WaitAsync within

                        match reason with
                        | "interrupt" -> f.host.Interrupt(sid "a") |> ignore
                        | "mute" ->
                            f.host.EditGroup(id, edit [ GroupMemberEdit.SetMuted(sid "a", true) ])
                            |> Result.defaultWith failtest
                            |> ignore
                        | "remove" ->
                            f.host.EditGroup(id, edit [ GroupMemberEdit.Remove(sid "a") ])
                            |> Result.defaultWith failtest
                            |> ignore
                        | "close" -> f.host.Close(sid "a")
                        | _ -> ()

                        release.SetResult()

                    do! settle f
                    Expect.isEmpty (f.host.GroupPendingWakes id) "entire chain cancelled"
                    Expect.isEmpty (f.store.Log(sid "b")) "second step never started"

                    Expect.hasLength
                        (history f |> List.filter (fun row -> row.senderKind = GroupActorKind.System))
                        1
                        "single notice"
                }
        testCaseTask "restart cancels an attached turn and its suffix once and runs unattached work"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "a", true; "b", false; "c", false ] |> ignore

                let enqueue dispatch =
                    f.store.PostGroupMessage(id, None, "request", dispatch, f.config.clock ())
                    |> Result.defaultWith failtest
                    |> ignore

                enqueue (serial [ "a"; "b" ])

                (f.store.GroupWakeCandidate(sid "a")
                 |> Option.bind (fun candidate ->
                     f.store.ClaimGroupWake(candidate, candidate.trees |> Seq.map _.id |> Set.ofSeq, f.config.clock ())))
                |> Option.get
                |> ignore

                enqueue (one "c")
                f.model.Reply(fun _ -> turn "recovered" [])
                use recovered = HostTestSupport.recoverHost (f.store, f.config)
                let! idle = recovered.WhenIdle within
                Expect.isTrue idle "pending work ran on startup"
                use again = HostTestSupport.recoverHost (f.store, f.config)
                Expect.isFalse (again.Busy()) "second restart is idle"

                Expect.equal
                    (history f
                     |> List.filter (fun m -> m.senderKind = GroupActorKind.System)
                     |> List.map _.content)
                    [ "An agent turn may have been interrupted before the host restarted." ]
                    "idempotent recovery"

                Expect.equal
                    (history f
                     |> List.filter (fun m -> m.senderKind = GroupActorKind.Agent)
                     |> List.map _.handle)
                    [ "c" ]
                    "only pending work ran"
            }
        testCaseTask "continue follows a removed speaker and explicit group_read leaves the delivery cursor alone"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "a", false; "b", false; "c", false ] |> ignore
                f.model.Reply(fun _ -> turn "speaker" [])
                post f "speak" (one "b") |> ignore
                do! settle f

                f.host.EditGroup(id, edit [ GroupMemberEdit.Remove(sid "b") ])
                |> Result.defaultWith failtest
                |> ignore

                let entered, release = gate (), gate ()

                f.model.ReplyAsync(fun _ _ ->
                    task {
                        entered.SetResult()
                        do! release.Task
                        return turn "" [ call "read" "group_read" """{"after":0,"limit":4}""" ]
                    })

                f.model.Reply(fun req ->
                    match (List.last req.messages).body with
                    | MessageBody.Result(_, TaskReply.Finished(Outcome.Returned [ Part.Text text ])) ->
                        Expect.stringContains text "note after claim" "read newest note"
                    | other -> failtestf "Expected history, got %O" other

                    turn "next speaker" [])

                f.host.ContinueGroup id |> Result.defaultWith failtest
                do! entered.Task.WaitAsync within

                let cursor () =
                    (f.store.GroupMember(sid "c")).Value.deliveredSeq

                let before = cursor ()
                post f "note after claim" GroupDispatch.NoteOnly |> ignore
                release.SetResult()
                do! settle f
                Expect.equal (List.last (history f)).handle "c" "position after removed speaker"
                Expect.equal (cursor ()) before "tool read never acknowledges unseen messages"
            }
        for operation in [ "archive"; "rewind"; "delete" ] do
            testCaseTask $"%s{operation} cancels an unattached serial chain before its successor becomes eligible"
            <| fun () ->
                task {
                    use f = fixture (fun c -> c)
                    create f [ "first", true; "next", false ] |> ignore

                    f.store.PostGroupMessage(
                        id,
                        None,
                        "pending",
                        GroupDispatch.All GroupOrder.Serial,
                        f.config.clock ()
                    )
                    |> Result.defaultWith failtest
                    |> ignore

                    Expect.isTrue (f.host.Busy()) "durable pending wake keeps the host busy"

                    match operation with
                    | "archive" ->
                        f.host.EditGroup(id, { edit [] with archived = Some true })
                        |> Result.defaultWith failtest
                        |> ignore
                    | "rewind" ->
                        let! rewound = f.host.Rewind(sid "first", None)
                        rewound |> Result.defaultWith failtest
                    | _ -> f.host.DeleteGroup id |> Result.defaultWith failtest

                    do! settle f
                    Expect.isEmpty (f.host.GroupPendingWakes id) "no remaining suffix"
                    Expect.isEmpty f.model.Requests "no successor turn"

                    if operation <> "delete" then
                        Expect.hasLength
                            (history f |> List.filter (fun m -> m.senderKind = GroupActorKind.System))
                            1
                            "stopped-chain notice"
                }
        testCaseTask "Bypass root cannot edit managed trees and a borrowed tree survives close and deletion"
        <| fun () ->
            task {
                let sealedIds, reclaimed = ConcurrentQueue<string>(), ConcurrentQueue<string>()
                let writes = ConcurrentQueue<string>()

                let writer =
                    { tool "edit" ToolKind.Edit within (fun path _ ->
                          writes.Enqueue path
                          returned "ok") with
                        target = fun _ path -> Ok(Target.Path path)
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            permissionScope =
                                fun _ scope _ ->
                                    Task.FromResult(
                                        Ok
                                            { scope with
                                                worktreeRoot = Some "/managed"
                                                readablePaths = [ "/managed/owned"; "/data/memory/project" ]
                                                protectedPaths = [ "/data" ]
                                            }
                                    )
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                            worktrees.seal =
                                fun wt _ ->
                                    sealedIds.Enqueue wt.id
                                    Task.FromResult(Ok { diffSummary = None; clean = true })
                            worktrees.reclaim =
                                fun wt _ ->
                                    reclaimed.Enqueue wt.id
                                    Task.FromResult(Ok())
                        })

                let wt: WorktreeRef =
                    {
                        id = "owner"
                        repoRoot = "/repo"
                        path = "/managed/owned"
                        baseCommit = "base"
                    }

                let now = f.config.clock ()
                f.store.RegisterWorktree(wt, None, now) |> Result.defaultWith failtest
                f.store.ActivateWorktree(wt.id, now) |> Result.defaultWith failtest

                let make workspace =
                    createdIn
                        f
                        { memberSettings with
                            workspace = workspace
                            tools = Set.singleton "edit"
                        }

                let owner = make (Workspace.Worktree(wt, WorkspaceAccess.ReadWrite))
                let reviewer = make (Workspace.Worktree(wt, WorkspaceAccess.ReadOnly))
                let root = make (Workspace.Dir("/repo", WorkspaceAccess.ReadWrite))

                for s, path in
                    [
                        root, "/data/memory/project/MEMORY.md"
                        root, "/managed/owned/a"
                        owner, "/managed/other/a"
                        owner, "/managed/owned/a"
                    ] do
                    f.model.Reply(fun _ -> turn "" [ call "edit" "edit" path ])
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f s.id "edit"
                    do! settle f

                Expect.equal
                    (List.ofSeq writes)
                    [ "/data/memory/project/MEMORY.md"; "/managed/owned/a" ]
                    "Bypass can edit project memory and the active owner can edit its tree"

                f.host.Close reviewer.id
                let! deleted = f.host.Delete(reviewer.id, false)
                Expect.isOk deleted "reviewer deleted"
                Expect.isEmpty sealedIds "borrowed tree was never sealed"
                Expect.isEmpty reclaimed "borrowed tree was never reclaimed"
                Expect.equal (f.store.GetWorktree wt.id).Value.state WorktreeState.Active "owner remains active"
            }
    ]
