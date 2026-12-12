module internal Galatea.Agent.HostGroupsTests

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

    let history (f: Fixture) = f.store.GroupHistory(id, 0L, 100)

    let gate () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let one name = GroupDispatch.Handles [ name ]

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

        testCaseTask "failed wake probing parks its pending wake until explicit Continue"
        <| fun () ->
            task {
                let mutable probes = 0
                let mutable broken = true

                let probe _ _ =
                    Interlocked.Increment(&probes) |> ignore

                    if broken then
                        raise (IOException "wake probe failed")

                    fun (_: WorktreeRecord) -> Task.FromResult false

                use f = fixture (fun c -> { c with worktrees.canRead = probe })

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
                Expect.isNonEmpty (f.store.GroupPendingWakes id) "the wake remains recoverable"
                broken <- false
                f.model.Reply(fun _ -> turn "recovered" [])
                post f "does not release the hold" GroupDispatch.NoteOnly |> ignore
                do! settle f
                Expect.equal probes 1 "a note cannot resume the blocked reader"
                f.host.ContinueGroup id |> Result.defaultWith failtest
                do! settle f
                Expect.equal probes 2 "one deliberate retry"
                Expect.isEmpty (f.store.GroupPendingWakes id) "Continue resumes the held receipt"
            }

        testCaseTask "bounded agent relay preserves posts and resets on human posts and Continue"
        <| fun () ->
            task {
                use f = fixture (fun c -> { c with maxGroupAutoHops = 1 })
                create f [ "lead", true; "peer", false ] |> ignore

                let notice =
                    "Automatic Group relay paused after 1 consecutive agent hops. Dispatch to a member or use Continue to resume."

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

                    Expect.isEmpty (f.store.GroupPendingWakes id) "no residual peer wake"
                    Expect.equal f.model.Requests.Length (round * 2) "one hop until next human intervention"
            }

        for name in [ "agent_spawn"; "agent_send" ] do
            testCaseTask $"%s{name} can yield a Group wake to a private helper"
            <| fun () ->
                task {
                    use f = fixture (fun c -> c)
                    create f [ "lead", true ] |> ignore
                    let lead = (f.store.Session(sid "lead")).Value

                    let request =
                        if name = "agent_spawn" then
                            """{"prompt":"private","workspace":"none","wait":true}"""
                        else
                            let child = childOf f lead

                            J.objectText
                                [
                                    "message", J.text "private"
                                    "session", J.text (sessionText child.id)
                                    "wait", J.boolean true
                                ]

                    f.model.Reply(fun _ -> turn "" [ call "delegate" name request ])
                    f.model.Reply(fun _ -> turn "child report" [])
                    f.model.Reply(fun _ -> turn "private follow-up" [])
                    post f "start" (one "lead") |> ignore
                    do! settle f

                    match outcomeOf f lead "delegate" with
                    | Outcome.Returned _ -> ()
                    | outcome -> failtestf "Expected accepted private delegation, got %O" outcome

                    Expect.equal (history f |> List.map _.content) [ "start" ] "private work never posts a Group reply"
                    Expect.isEmpty (f.store.GroupPendingWakes id) "yield settles the wake"
                    Expect.hasLength f.model.Requests 3 "parent, child and private continuation all run"
                }

        testCaseTask "agent_send with a failed sibling call leaves the Group wake attached"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "lead", true ] |> ignore
                let lead = (f.store.Session(sid "lead")).Value
                let child = childOf f lead

                let request =
                    J.objectText
                        [
                            "message", J.text "private"
                            "session", J.text (sessionText child.id)
                            "wait", J.boolean true
                        ]

                let continued, finishGroup, finishChild = gate (), gate (), gate ()

                let respond (request: ModelRequest) (token: CancellationToken) =
                    task {
                        if (List.last request.messages).session = lead.id then
                            continued.SetResult()
                            do! finishGroup.Task.WaitAsync token
                            return turn "Group reply" []
                        else
                            do! finishChild.Task.WaitAsync token
                            return turn "child report" []
                    }

                f.model.Reply(fun _ ->
                    turn "" [ call "send" "agent_send" request; call "bad" "group_read" """{"limit":0}""" ])

                f.model.ReplyAsync respond
                f.model.ReplyAsync respond
                f.model.Reply(fun _ -> turn "private follow-up" [])
                post f "start" (one "lead") |> ignore

                try
                    do! continued.Task.WaitAsync within
                    Expect.isTrue (f.host.IsGroupTurnActive lead.id) "the Group turn still owns its wake"
                    Expect.hasLength (f.store.GroupPendingWakes id) 1 "the failed batch did not settle the wake"

                    match outcomeOf f lead "send" with
                    | Outcome.Returned _ -> ()
                    | outcome -> failtestf "Expected successful send, got %O" outcome

                    match outcomeOf f lead "bad" with
                    | Outcome.Failed _ -> ()
                    | outcome -> failtestf "Expected failed Group read, got %O" outcome
                finally
                    finishGroup.TrySetResult() |> ignore
                    finishChild.TrySetResult() |> ignore

                do! settle f

                Expect.equal
                    (history f |> List.map _.content)
                    [ "start"; "Group reply" ]
                    "natural Group reply settles the wake"

                Expect.isEmpty (f.store.GroupPendingWakes id) "no pending wake after the natural reply"
            }

        testCaseTask "private input cannot publish or yield through group_post even with a background leaf"
        <| fun () ->
            task {
                let run, release = gate (), gate ()
                let entered, finishWake = gate (), gate ()

                let probe =
                    { tool "probe" ToolEffect.ReadOnly TimeSpan.Zero (fun _ token ->
                          task {
                              run.SetResult()
                              do! release.Task.WaitAsync token
                              return Outcome.Returned []
                          }) with
                        inlineWait = fun _ -> ToolInlineWait.Background
                    }

                use f =
                    fixture (fun config ->
                        { config with
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ probe ]
                        })

                let member_ =
                    { memberSettings with
                        tools = memberSettings.tools.Add "probe"
                    }

                let lead = sid "lead"

                f.host.CreateGroup(
                    id,
                    "Team",
                    [ GroupMemberEdit.Add(GroupMemberSession.Create(lead, member_), "lead", true) ]
                )
                |> Result.defaultWith failtest
                |> ignore

                let privateInput =
                    MessageBody.Input(Source.Task(TaskId "prior"), [ Part.Text "private input" ])

                f.model.ReplyAsync(fun _ token ->
                    task {
                        entered.SetResult()
                        do! finishWake.Task.WaitAsync token
                        return turn "Group reply" []
                    })

                f.model.Reply(fun request ->
                    Expect.isFalse (f.host.IsGroupTurnActive lead) "the member is processing a private input"
                    Expect.equal (List.last request.messages).body privateInput "the private input was attached"

                    turn
                        ""
                        [
                            call "handoff" "group_post" """{"message":"handoff","wait":true}"""
                            call "bad" "group_read" """{"limit":0}"""
                            call "work" "probe" "{}"
                        ])

                f.model.Reply(fun _ -> turn "private follow-up" [])
                post f "start" (one "lead") |> ignore

                try
                    do! entered.Task.WaitAsync within

                    f.store.Queue(lead, privateInput, f.config.clock ())
                    |> Result.defaultWith failtest
                    |> ignore

                    finishWake.SetResult()
                    do! run.Task.WaitAsync within
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the private turn ends while the leaf is still running"

                    Expect.equal (history f |> List.map _.content) [ "start"; "Group reply" ] "no private post"

                    Expect.isTrue
                        (f.Bodies lead
                         |> List.exists (function
                             | MessageBody.Result("handoff", TaskReply.Finished(Outcome.Failed reason)) ->
                                 reason.Contains("active Group turn", StringComparison.Ordinal)
                             | _ -> false))
                        "the denied post has a durable result"

                    Expect.hasLength f.model.Requests 3 "the refused private post cannot yield"
                    f.model.Reply(fun _ -> turn "background follow-up" [])
                finally
                    finishWake.TrySetResult() |> ignore
                    release.TrySetResult() |> ignore

                do! settle f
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
                        {
                            id = "p"
                            nonInteractive = false
                            digest = "p"
                        },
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
                        (Part.text (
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

                Expect.isError
                    (f.host.PostGroupMessage(id, "named", GroupDispatch.Handles [ "c"; "A" ]))
                    "muted named member"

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
                    f.host.PostGroupMessage(id, "targeted", GroupDispatch.Handles names, client)

                let first = dispatch [ "@C"; "b"; "c" ]
                Expect.isOk first "handles"
                Expect.equal (dispatch [ "c"; "@B" ]) first "normalized replay"
                Expect.equal (dispatch [ "b"; "c" ]) first "recipient order is immaterial"
                do! settle f

                Expect.equal
                    (history f |> List.skip 5 |> List.map _.handle |> Set.ofList)
                    (set [ "b"; "c" ])
                    "distinct recipients answered"

                for _ in 1..2 do
                    f.model.Reply(fun _ -> turn "parallel" [])

                post f "all" (GroupDispatch.All) |> ignore
                do! settle f

                Expect.equal
                    (history f
                     |> List.filter (fun r -> r.content = "parallel")
                     |> List.map _.handle
                     |> Set.ofList)
                    (set [ "c"; "b" ])
                    "all eligible"

                post f "note" GroupDispatch.NoteOnly |> ignore
                Expect.isEmpty (f.store.GroupPendingWakes id) "note only"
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
        testCaseTask "target #65 reaches the model after 64 silent notes"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "reader", false ] |> ignore

                for i in 1..64 do
                    post f (string i) GroupDispatch.NoteOnly |> ignore

                f.model.Reply(fun _ -> turn "seen" [])
                post f "targeted" (GroupDispatch.Handles [ "reader" ]) |> ignore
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
                Expect.isEmpty (f.store.GroupPendingWakes id) "completed wake"
            }
        testCaseTask "only the last ordered call can publish and yield"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "first", false ] |> ignore

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "early" "group_post" """{"message":"early","wait":true}"""
                            call "last" "group_post" """{"message":"last","wait":true}"""
                        ])

                post f "start" (one "first") |> ignore
                do! settle f
                Expect.equal (history f |> List.map _.content) [ "start"; "last" ] "no rejected post"
                Expect.hasLength f.model.Requests 1 "the last call yielded"

                Expect.isTrue
                    (f.Bodies(sid "first")
                     |> List.exists (function
                         | MessageBody.Result("early", TaskReply.Finished(Outcome.Failed reason)) ->
                             reason.Contains("last ordered", StringComparison.Ordinal)
                         | _ -> false))
                    "the earlier call failed before publishing"
            }
        for terminalYield in [ true; false ] do
            let name =
                if terminalYield then
                    "a terminal yield is durable when the first public post event arrives"
                else
                    "a natural Group reply settles its wake at assistant commit"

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
                                            | Event.GroupMessage { content = "handoff" } -> terminalYield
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

                    create f [ "first", false ] |> ignore

                    f.model.Reply(fun _ ->
                        if terminalYield then
                            turn
                                ""
                                [
                                    call "yield" "group_post" """{"message":"handoff","wait":true}"""
                                    call "bad" "group_read" """{"limit":0}"""
                                ]
                        else
                            turn "handoff" [])

                    post f "start" (one "first") |> ignore
                    do! settle f
                    Expect.hasLength f.model.Requests 1 "only the explicit recipient runs"
                    use store = Store.Open(restartDir f.directory)
                    Expect.isEmpty (store.GroupPendingWakes id) "wake settled atomically"

                    if terminalYield then
                        Expect.isTrue
                            (store.Path(sid "first")
                             |> List.exists (fun m ->
                                 match m.body with
                                 | MessageBody.Result("yield", TaskReply.Finished(Outcome.Returned _)) -> true
                                 | _ -> false))
                            "public visibility includes the result"

                        Expect.isEmpty (store.UnfinishedTasks(sid "first")) "the batch was sealed"

                    let model = FakeModel()

                    use restarted =
                        Host.Start(store, HostConfig.defaults store (fun _ -> model.Adapter) [])

                    let! idle = restarted.WhenIdle within
                    Expect.isTrue idle "committed work stays settled"
                    Expect.isEmpty model.Requests "no replay"

                    Expect.equal
                        (store.GroupHistory(id, 0L, 10) |> List.map _.content)
                        [ "start"; "handoff" ]
                        "no recovery cancellation"
                }
        testCaseTask "queued task work alternates with group wakes and cannot publish or settle a Group turn"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "a", false ] |> ignore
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
                    let live = f.store.GroupPendingWakes id
                    Expect.equal (f.host.IsGroupTurnActive(sid "a")) (not privateTurn) "destination"

                    if privateTurn then
                        Expect.hasLength live 1 "private turn leaves the wake pending"

                        Expect.equal
                            (List.last req.messages).body
                            (MessageBody.Input(Source.Task(TaskId "task"), [ Part.Text "private report" ]))
                            "ordinary work is served first"

                f.model.Reply(fun req ->
                    inspect true req
                    turn "private reply" [])

                f.model.Reply(fun req ->
                    inspect false req
                    turn "second" [])

                post f "later" (one "a") |> ignore
                release.SetResult()
                do! settle f

                Expect.equal
                    (history f
                     |> List.filter (fun m -> m.senderKind = GroupActorKind.Agent)
                     |> List.map _.content)
                    [ "first"; "second" ]
                    "only wake owners publish"

                Expect.hasLength f.model.Requests 3 "new wake arriving during the first turn survived"
            }
        testCaseTask
            "a failed post leaves natural auto-post enabled and a successful post suppresses the automatic final post"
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
            }
        for reason in [ "incomplete"; "interrupt"; "mute"; "remove"; "close"; "budget"; "failure" ] do
            testCaseTask $"%s{reason} settles the affected wake independently"
            <| fun () ->
                task {
                    use f = fixture (fun c -> c)
                    create f [ "a", true; "c", false ] |> ignore
                    let entered, release = gate (), gate ()

                    if reason = "budget" then
                        f.host.SetBudget(sid "a", Some 0L)
                    elif reason = "failure" then
                        f.model.Fail
                            {
                                kind = ProviderErrorKind.Other
                                message = "failed"
                                started = true
                                retryOverride = None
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

                    post f "request" (one "a") |> ignore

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
                    Expect.isEmpty (f.store.GroupPendingWakes id) "settled wakes drain"

                    Expect.isFalse
                        (history f |> List.exists (fun row -> row.content = "unfinished"))
                        "incomplete text stays private"
                }
        testCaseTask "restart cancels an attached turn once and runs unattached work"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "a", true; "c", false ] |> ignore

                let enqueue dispatch =
                    f.store.PostGroupMessage(id, "request", dispatch, f.config.clock ())
                    |> Result.defaultWith failtest
                    |> ignore

                enqueue (one "a")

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
        testCaseTask "group_read pages complete posts and sees a same-batch post only after commit"
        <| fun () ->
            task {
                use f = fixture (fun c -> c)
                create f [ "reader", false ] |> ignore
                let reader = sid "reader"
                let large = String.replicate 4096 "🌐"

                for _ in 1..4 do
                    post f large GroupDispatch.NoteOnly |> ignore

                let page = GroupTimeline.readPage 32 (history f)
                Expect.isLessThanOrEqual (GroupTimeline.bytes page) 65536 "UTF-8 page bound"
                Expect.stringContains page (large + "\n[next_after=3]") "a complete post precedes the cursor"
                Expect.isFalse (page.Contains("[#4]", StringComparison.Ordinal)) "next post starts on the next page"

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "post" "group_post" """{"message":"new"}"""
                            call "read" "group_read" """{"after":4}"""
                            call "oversized" "group_read" """{"limit":65}"""
                        ])

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "page" "group_read" """{"after":4,"limit":1}"""
                            call "next" "group_read" """{"after":5}"""
                        ])

                f.model.Reply(fun _ -> turn "" [])
                post f "start" (one "reader") |> ignore
                do! settle f

                let result id =
                    f.Bodies reader
                    |> List.pick (function
                        | MessageBody.Result(key, TaskReply.Finished outcome) when key = id -> Some outcome
                        | _ -> None)

                let returned text = Outcome.Returned [ Part.Text text ]
                Expect.equal (result "read") (returned "[#5] @You: start") "no uncommitted sibling"
                Expect.equal (result "oversized") (Outcome.Failed "Invalid group_read arguments.") "bounded request"
                Expect.equal (result "page") (returned "[#5] @You: start\n[next_after=5]") "row limit"
                Expect.equal (result "next") (returned "[#6] @reader: new") "committed post"
                Expect.equal (f.store.GroupMember reader).Value.deliveredSeq 5L "manual reads do not acknowledge"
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
            testCaseTask $"%s{operation} cancels an unattached wake"
            <| fun () ->
                task {
                    use f = fixture (fun c -> c)
                    create f [ "first", true; "next", false ] |> ignore

                    f.store.PostGroupMessage(id, "pending", one "first", f.config.clock ())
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
                    Expect.isEmpty (f.store.GroupPendingWakes id) "no pending wake"
                    Expect.isEmpty f.model.Requests "cancelled wake never starts"
                }
        testCaseTask "Bypass root cannot edit managed trees and a borrowed tree survives close and deletion"
        <| fun () ->
            task {
                let sealedIds, reclaimed = ConcurrentQueue<string>(), ConcurrentQueue<string>()
                let writes = ConcurrentQueue<string>()

                let writer =
                    { tool "edit" ToolEffect.IsolatedWrite within (fun path _ ->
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
