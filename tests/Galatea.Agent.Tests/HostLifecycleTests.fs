module internal Galatea.Agent.HostLifecycleTests

open Galatea.Core
open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let inlineDeadlineTest =
    let check =
        testCaseTask "finished inline waits release their long deadline timers"
        <| fun () ->
            task {
                let record: TaskRecord =
                    {
                        id = TaskId "inline"
                        session = SessionId "session"
                        turn = MessageId "issuing-turn"
                        callId = "call"
                        name = "probe"
                        arguments = "{}"
                        state = (TaskState.Active ActiveTaskState.Running)
                        facts = None
                        output = FileRef "tasks/inline.out"
                        startedAt = None
                        finishedAt = None
                    }

                let outcome = Outcome.Returned []

                let completion =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let before = Timer.ActiveCount

                let waits =
                    [|
                        for _ in 1..64 ->
                            HostTools.reply
                                (fun _ -> Some outcome)
                                record
                                completion.Task
                                (TimeSpan.FromMinutes 10.)
                                CancellationToken.None
                    |]

                Expect.isGreaterThanOrEqual (Timer.ActiveCount - before) 64L "each pending wait armed a timer"
                completion.SetResult()
                let! replies = Task.WhenAll waits

                Expect.isTrue
                    (replies |> Array.forall ((=) (TaskReply.Finished outcome)))
                    "each wait returns its result"

                Expect.isLessThan (Timer.ActiveCount - before) 32L "finished waits did not retain their deadlines"
            }

    testSequenced check

let lifecycleRegressions =
    [
        testCaseTask "Deny and non-interactive turns hide ask_user and resolve every prompt without suspension"
        <| fun () ->
            task {
                for policy, nonInteractive, verdict in
                    [
                        EscalationPolicy.Deny, false, None
                        EscalationPolicy.Ask, true, None
                        EscalationPolicy.Auto, true, Some(Ok Verdict.Allow)
                        EscalationPolicy.Auto, true, Some(Ok Verdict.Block)
                        EscalationPolicy.Auto, true, Some(Error "failure")
                        EscalationPolicy.Auto, true, None
                    ] do
                    let mutable classified = false

                    let classify (_: ClassifyRequest) (cancellation: CancellationToken) =
                        task {
                            classified <- true

                            match verdict with
                            | Some result -> return result |> Result.map (fun value -> value, Usage.zero)
                            | None ->
                                do! Task.Delay(1000, cancellation)
                                return Ok(Verdict.Allow, Usage.zero)
                        }

                    use f =
                        fixture (fun config ->
                            { config with
                                classifier = Some classify
                                classifierTimeout = TimeSpan.FromMilliseconds 50.
                            })

                    let session =
                        createdIn
                            f
                            { settings PermissionMode.Default with
                                escalation = policy
                            }

                    f.model.Reply(fun request ->
                        Expect.isFalse
                            (request.tools |> List.exists (fun tool -> tool.name = "ask_user"))
                            "hidden schema"

                        turn "" [ call "a" "ask_user" """{"question":"Continue?"}"""; call "b" "run" "make" ])

                    f.model.Reply(fun _ -> turn "finished" [])

                    f.host.SendWhenIdle(
                        session.id,
                        Source.User,
                        [ Part.Text "go" ],
                        {
                            id = "id"
                            digest = "digest"
                            nonInteractive = nonInteractive
                        },
                        None,
                        None
                    )
                    |> Result.defaultWith failtest
                    |> ignore

                    do! settle f
                    Expect.equal classified (policy = EscalationPolicy.Auto) "only Auto consults the classifier"
                    Expect.equal f.model.Requests.Length 2 "normal completion without an approval"
                    let records = f.store.Tasks session.id
                    Expect.hasLength records 2 "both calls settled"

                    for record in records do
                        match record.name, record.state with
                        | "run", TaskState.Done(Outcome.Returned _) when verdict = Some(Ok Verdict.Allow) -> ()
                        | "run", TaskState.Done(Outcome.Denied _) when verdict = Some(Ok Verdict.Allow) ->
                            failtest "An Auto allow must still run in print mode"
                        | _, TaskState.Done(Outcome.Denied reason) ->
                            if nonInteractive then
                                Expect.stringContains reason "Non-interactive" "explains refusal"
                        | _ -> failtestf "Unexpected result for %s: %O" record.name record.state
            }

        testCaseTask "shell classification receives the effect of each requested scope"
        <| fun () ->
            task {
                let reviewed = System.Collections.Concurrent.ConcurrentQueue<Target * ToolEffect>()

                let shell =
                    { tool "shell" ToolEffect.IsolatedWrite within (fun _ _ -> returned "ok") with
                        target =
                            fun _ arguments ->
                                Ok(
                                    Target.Scope(
                                        if arguments = "network" then
                                            CommandScope.NetworkSandbox
                                        else
                                            CommandScope.Unsandboxed
                                    )
                                )
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ shell ]
                            classifier =
                                Some(fun request _ ->
                                    reviewed.Enqueue(request.subject.target, request.subject.effect)
                                    Task.FromResult(Ok(Verdict.Allow, Usage.zero)))
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Default with
                            tools = Set.singleton "shell"
                        }

                f.model.Reply(fun _ -> turn "" [ call "network" "shell" "network"; call "host" "shell" "host" ])
                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "run"
                do! settle f

                Expect.sequenceEqual
                    reviewed
                    [
                        Target.Scope CommandScope.NetworkSandbox, ToolEffect.ControlledNetwork
                        Target.Scope CommandScope.Unsandboxed, ToolEffect.HostOrExternal
                    ]
                    "the classifier sees the actual command boundaries"
            }

        testCaseTask "queued non-interactive input suppresses prompts until the next turn"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "outside" "run" "make" ])
                f.model.Reply(fun _ -> turn "finished" [])

                let client =
                    {
                        id = "queued"
                        digest = "queued"
                        nonInteractive = true
                    }

                f.host.Send(s.id, [ Part.Text "queued" ], client)
                |> Result.defaultWith failtest
                |> ignore

                do! settle f

                match outcomeOf f s "outside" with
                | Outcome.Denied reason -> Expect.stringContains reason "Non-interactive" "no suspension"
                | other -> failtestf "Expected refusal, got %O" other

                Expect.hasLength f.model.Requests 2 "the model received its refusal"

                for request in f.model.Requests do
                    Expect.isFalse
                        (request.tools |> List.exists (fun tool -> tool.name = "ask_user"))
                        "no prompt schema"

                f.model.Reply(fun _ -> turn "interactive" [])
                send f s.id "ordinary input"
                do! settle f

                Expect.exists
                    (List.last f.model.Requests).tools
                    (fun tool -> tool.name = "ask_user")
                    "ordinary tools restored"
            }

        testCaseTask "entering Deny requires stopping both running and waiting turns"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings
                let entered = signal ()

                f.model.ReplyAsync(fun _ token ->
                    task {
                        entered.SetResult()
                        do! f.release.Task.WaitAsync token
                        return turn "" [ call "outside" "run" "make" ]
                    })

                let bind () =
                    f.host.Bind(
                        session.id,
                        fun settings ->
                            Ok
                                { settings with
                                    escalation = EscalationPolicy.Deny
                                }
                    )

                let refused = Error "Stop the current turn before switching escalation to Deny."
                send f session.id "start"

                try
                    do! entered.Task.WaitAsync within
                    Expect.equal (bind ()) refused "model step"
                finally
                    f.release.TrySetResult() |> ignore

                do! settle f
                let prompt = f.events |> Seq.choose permissionPrompt |> Seq.exactlyOne
                Expect.equal (bind ()) refused "permission prompt"

                Expect.equal
                    (f.store.RequireSession session.id).settings.escalation
                    EscalationPolicy.Ask
                    "binding intact"

                f.model.Reply(fun _ -> turn "finished" [])
                Expect.isOk (f.host.Answer(prompt.id, false)) "resolve the prompt"
                do! settle f
                Expect.isOk (bind ()) "idle Session can enter Deny"
            }

        testCaseTask "isolated admission validates a response schema before committing the binding and input"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings
                let next = { session.settings with model = "next" }

                let sendStructured schema =
                    f.host.SendWhenIdle(
                        session.id,
                        Source.User,
                        [ Part.Text "Question" ],
                        {
                            id = "structured"
                            nonInteractive = false
                            digest = schema
                        },
                        Some(fun _ -> Ok next),
                        Some 1_000L,
                        responseSchema = schema
                    )

                Expect.isError (sendStructured """{"type":42}""") "invalid schema"
                Expect.equal (f.store.RequireSession session.id) session "the binding and budget were not committed"
                Expect.isEmpty (f.store.Log session.id) "the input was not admitted"

                let schema = """{"type":"object"}"""

                f.model.Reply(fun request ->
                    Expect.equal request.settings next "valid binding"
                    Expect.equal request.responseSchema (Some schema) "schema reaches the provider"
                    turn "{}" [])

                sendStructured schema |> Result.defaultWith failtest |> ignore
                do! settle f
                Expect.equal (lastText (List.rev (f.Bodies session.id))) (Some "{}") "valid structured reply"
            }

        testCaseTask "idle admission isolates tools, Waiting and a Stop hook until the receipt finishes"
        <| fun () ->
            task {
                let signal () =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let toolEntered, releaseTool, stopEntered, releaseStop =
                    signal (), signal (), signal (), signal ()

                use f =
                    fixture (fun config ->
                        let probe =
                            tool "probe" ToolEffect.ReadOnly within (fun _ token ->
                                task {
                                    toolEntered.SetResult()
                                    do! releaseTool.Task.WaitAsync token
                                    return Outcome.Returned [ Part.Text "tool result" ]
                                })

                        let snapshot = config.toolSnapshot ()

                        { config with
                            toolSnapshot =
                                fun () ->
                                    { snapshot with
                                        adapters =
                                            snapshot.adapters
                                            |> List.map (fun item -> if item.spec.name = "probe" then probe else item)
                                    }
                            stop =
                                fun _ text token ->
                                    task {
                                        if text = "revise" then
                                            stopEntered.SetResult()
                                            do! releaseStop.Task.WaitAsync token
                                            return Error "Stop asks for another step"
                                        else
                                            return Ok()
                                    }
                        })

                let session = createdIn f askSettings

                let later = MessageBody.Input(Source.User, [ Part.Text "queued during tool" ])
                let duringHook = MessageBody.Input(Source.User, [ Part.Text "queued during hook" ])

                let isolated answer calls (request: ModelRequest) =
                    let bodies = request.messages |> List.map _.body

                    Expect.contains
                        bodies
                        (MessageBody.Input(Source.User, [ Part.Text "isolated prompt" ]))
                        "initial input"

                    Expect.isFalse (List.contains later bodies) "ordinary work stays queued"
                    Expect.isFalse (List.contains duringHook bodies) "new work stays queued during Stop"
                    turn answer calls

                f.model.Reply(isolated "" [ call "probe" "probe" "{}" ])
                f.model.Reply(isolated "" [ call "ask" "ask_user" """{"question":"Proceed?"}""" ])
                f.model.Reply(isolated "revise" [])
                f.model.Reply(isolated "answer" [])

                f.model.Reply(fun request ->
                    let bodies = request.messages |> List.map _.body
                    Expect.contains bodies later "ordinary input attaches after release"
                    Expect.contains bodies duringHook "both queued inputs attach"
                    turn "next answer" [])

                let admitted = sendWhenIdle f session.id "isolated prompt"
                let doneEvent = Event.TurnFinished(session.id, admitted.message.id)
                Expect.isFalse admitted.queued "the receipt starts attached"
                Expect.isTrue (isAttached f.store session.id admitted.message.id) "durable attachment"
                Expect.isFalse (f.host.IsGroupTurnActive session.id) "client receipt is private"

                do! toolEntered.Task.WaitAsync within
                let retry = sendWhenIdle f session.id "isolated prompt"

                Expect.equal
                    (retry.message.id, retry.sequence)
                    (admitted.message.id, admitted.sequence)
                    "idempotent during work"

                send f session.id "queued during tool"
                releaseTool.SetResult()

                do! settle f

                Expect.isTrue
                    (sessionState f session.id
                     |> Option.exists (function
                         | SessionState.WaitingForUser _ -> true
                         | _ -> false))
                    "the turn is parked"

                Expect.isFalse (f.events |> Seq.contains doneEvent) "Waiting retains the receipt"
                Expect.isFalse (f.host.IsGroupTurnActive session.id) "waiting client receipt stays private"

                let question =
                    f.store.UnfinishedTasks session.id
                    |> List.find (fun task -> task.state = ActiveTaskState.WaitingForAnswer)

                f.host.Respond(question.id, "yes") |> Result.defaultWith failtest
                do! stopEntered.Task.WaitAsync within
                Expect.isFalse (f.events |> Seq.contains doneEvent) "Stop hook retains the receipt"
                let (MessageId inputId) = admitted.message.id

                let lookup () =
                    f.store.LookupRun(RunKey.Input inputId) |> Option.get

                Expect.equal (lookup ()).status RunStatus.Active "the hook can still reject this answer"
                send f session.id "queued during hook"
                releaseStop.SetResult()
                do! settle f
                Expect.hasLength f.model.Requests 5 "the next batch starts once after the isolated turn"

                let events = List.ofSeq f.events
                let input = List.findIndex ((=) (Event.MessageAppended admitted)) events

                let firstDelta =
                    events
                    |> List.findIndex (function
                        | Event.Delta _ -> true
                        | _ -> false)

                let doneIndex = List.findIndex ((=) doneEvent) events

                let appendIndex body =
                    events
                    |> List.findIndex (function
                        | Event.MessageAppended stored -> stored.message.body = body
                        | _ -> false)

                Expect.isLessThan input firstDelta "attachment is published before streaming"

                Expect.isLessThan
                    (appendIndex (MessageBody.Assistant(turn "answer" [])))
                    doneIndex
                    "commit before completion"

                Expect.isLessThan doneIndex (appendIndex later) "completion before the next input"
                Expect.hasLength (List.filter ((=) doneEvent) events) 1 "the receipt finishes once"
                let run = lookup ()
                Expect.equal run.attempts 4L "two tool steps, a rejected answer and a final answer"

                match run.status with
                | RunStatus.Answered answer ->
                    let stored, _ = f.store.ReadRecord(session.id, MessageId answer) |> Option.get

                    Expect.equal
                        stored.message.body
                        (MessageBody.Assistant(turn "answer" []))
                        "only the approved answer"
                | status -> failtestf "expected answer, got %O" status

                let retry = sendWhenIdle f session.id "isolated prompt"

                Expect.equal
                    (retry.message.id, retry.sequence)
                    (admitted.message.id, admitted.sequence)
                    "idempotent after completion"

                do! settle f
                Expect.hasLength f.model.Requests 5 "redelivery does not run again"
            }

        testCaseTask "ordinary input queued during an isolated Stop hook leaves both turns their own block limit"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let resume =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun config ->
                        { config with
                            stop =
                                fun _ text token ->
                                    task {
                                        if text = "2" then
                                            entered.SetResult()
                                            do! resume.Task.WaitAsync token

                                        return Error text
                                    }
                        })

                let session = createdIn f askSettings

                for n in 1..9 do
                    f.model.Reply(fun _ -> turn (string n) [])

                sendWhenIdle f session.id "isolated input" |> ignore
                do! entered.Task.WaitAsync within
                send f session.id "ordinary input"
                resume.SetResult()
                do! settle f

                let reasons =
                    f.Bodies session.id
                    |> List.choose (function
                        | MessageBody.Input(Source.System "hook:stop", [ Part.Text text ]) -> Some text
                        | _ -> None)

                Expect.equal reasons [ "1"; "2"; "3"; "5"; "6"; "7" ] "each turn can block three times"
                Expect.hasLength f.model.Requests 8 "both turns finish after four steps each"

                Expect.equal
                    (f.model.Requests[4].messages |> List.last |> _.body)
                    (MessageBody.Input(Source.User, [ Part.Text "ordinary input" ]))
                    "ordinary input starts the next turn after the isolated turn reaches its limit"
            }

        testCaseTask "receipt cancellation interrupts active or Waiting work and hands off ordinary input"
        <| fun () ->
            task {
                for waiting in [ false; true ] do
                    use f = fixture id
                    let session = createdIn f askSettings

                    let holdNext =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let entered =
                        TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

                    if waiting then
                        f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"Proceed?"}""" ])
                    else
                        f.model.ReplyAsync(fun _ token ->
                            task {
                                entered.SetResult token
                                do! Task.Delay(Timeout.Infinite, token)
                                return turn "should be interrupted" []
                            })

                    f.model.ReplyAsync(fun _ token ->
                        task {
                            do! holdNext.Task.WaitAsync token
                            return turn "ordinary answer" []
                        })

                    let receipt = (sendWhenIdle f session.id "interrupt this").message.id

                    let unrelated = MessageId "different receipt"

                    if waiting then
                        do! settle f

                        let question = f.store.UnfinishedTasks session.id |> List.exactlyOne
                        Expect.equal question.state ActiveTaskState.WaitingForAnswer "parked"

                        f.host.Interrupt(session.id, input = unrelated)

                        Expect.equal
                            (f.store.Task question.id).Value.state
                            (TaskState.Active question.state)
                            "wrong receipt leaves the question open"
                    else
                        let! token = entered.Task.WaitAsync within
                        f.host.Interrupt(session.id, input = unrelated)
                        Expect.isFalse token.IsCancellationRequested "wrong receipt leaves the active token alone"

                    send f session.id "continue"
                    f.host.Interrupt(session.id, input = receipt)
                    do! eventually (fun () -> f.model.Requests.Length = 2) "ordinary input wakes after cancellation"

                    f.host.Interrupt(session.id, input = receipt)
                    holdNext.SetResult()
                    do! settle f

                    let events = List.ofSeq f.events

                    let doneIndex =
                        List.findIndex ((=) (Event.TurnFinished(session.id, receipt))) events

                    let interruption =
                        events
                        |> List.findIndex (function
                            | Event.MessageAppended stored -> stored.message.body = MessageBody.Notice "Interrupted."
                            | _ -> false)

                    Expect.isLessThan interruption doneIndex "the interrupted turn is committed before completion"

                    Expect.equal
                        (List.last (f.Bodies session.id))
                        (MessageBody.Assistant(turn "ordinary answer" []))
                        "late Cancel leaves the next token alive"
            }

        testCaseTask "receipt cancellation preserves an earlier Session interrupt"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings

                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let resume =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                f.model.ReplyAsync(fun _ token ->
                    task {
                        entered.SetResult()
                        do! resume.Task.WaitAsync within
                        token.ThrowIfCancellationRequested()
                        return turn "isolated reply" []
                    })

                f.model.Reply(fun _ -> turn "ordinary reply" [])
                let receipt = (sendWhenIdle f session.id "interrupt this").message.id
                do! entered.Task.WaitAsync within

                let queued =
                    f.host.Send(session.id, [ Part.Text "leave queued" ])
                    |> Result.defaultWith failtest

                f.host.Interrupt session.id
                f.host.Interrupt(session.id, input = receipt)
                resume.SetResult()
                do! settle f

                Expect.contains (f.Bodies session.id) (MessageBody.Notice "Interrupted.") "the isolated step stopped"
                Expect.contains f.events (Event.TurnFinished(session.id, receipt)) "the isolated receipt finished"

                let stored =
                    f.store.Log session.id
                    |> List.find (fun stored -> stored.message.id = queued.message.id)

                Expect.isTrue stored.queued "ordinary input stays queued"
                Expect.hasLength f.model.Requests 1 "ordinary input does not run"
            }

        testCaseTask "a background handle finishes its receipt before the task reports back"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings
                f.model.Reply(fun _ -> turn "starting" [ call "background" "slow" "{}" ])

                f.model.Reply(fun request ->
                    Expect.isTrue
                        (request.messages
                         |> List.exists (fun message ->
                             match message.body with
                             | MessageBody.Result("background", TaskReply.Started _) -> true
                             | _ -> false))
                        "the model receives the handle"

                    turn "collecting later" [])

                f.model.Reply(fun request ->
                    Expect.isTrue
                        (request.messages
                         |> List.exists (fun message ->
                             match message.body with
                             | MessageBody.Input(Source.Task _, _) -> true
                             | _ -> false))
                        "the late task report starts another turn"

                    turn "collected" [])

                let receipt = (sendWhenIdle f session.id "start background work").message.id
                let finished = Event.TurnFinished(session.id, receipt)

                try
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the model loop finishes while the task runs"
                    Expect.contains (List.ofSeq f.events) finished "the receipt already finished"
                    Expect.hasLength f.model.Requests 2 "no report before task completion"
                finally
                    f.release.TrySetResult() |> ignore

                do! settle f
                Expect.hasLength f.model.Requests 3 "the background report ran next"
                Expect.hasLength (f.events |> Seq.filter ((=) finished)) 1 "completion is emitted once"
            }

        testCaseTask "admitted input survives startup recovery even when the worker never enters the model"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings

                let accept (host: Host) =
                    host.SendWhenIdle(
                        session.id,
                        Source.User,
                        [ Part.Text "persistent prompt" ],
                        {
                            id = "print"
                            nonInteractive = true
                            digest = "digest"
                        },
                        None,
                        (None: int64 option)
                    )
                    |> Result.defaultWith failtest

                f.host.Bind(
                    session.id,
                    fun settings ->
                        let receipt = (accept f.host).message.id
                        Expect.isTrue (isAttached f.store session.id receipt) "already attached before the step"
                        f.host.Interrupt(session.id, input = receipt)
                        Ok settings
                )
                |> Result.defaultWith failtest

                do! settle f
                Expect.isEmpty f.model.Requests "the worker was interrupted before the model"
                let receipt = (accept f.host).message.id
                f.CloseStore()
                use reopened = Store.Open f.directory
                use restarted = HostTestSupport.recoverHost (reopened, f.config)
                Expect.isTrue (isAttached reopened session.id receipt) "startup preserves the receipt"
                let replayed = accept restarted
                Expect.equal replayed.message.id receipt "redelivery can find the original input"
                Expect.isTrue replayed.nonInteractive "the stored receipt retains the turn policy"

                Expect.equal
                    (reopened.RequireSession session.id).settings.escalation
                    EscalationPolicy.Ask
                    "persisted escalation"

                f.model.Reply(fun _ -> turn "interactive again" [])

                restarted.Send(session.id, [ Part.Text "next" ])
                |> Result.defaultWith failtest
                |> ignore

                let! idle = restarted.WhenIdle within
                Expect.isTrue idle "the interactive follow-up finished"

                Expect.exists
                    (List.exactlyOne f.model.Requests).tools
                    (fun tool -> tool.name = "ask_user")
                    "interactive after restart"
            }

        testCaseTask "closing an attached Waiting receipt publishes closure before completion"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"Proceed?"}""" ])
                let receipt = (sendWhenIdle f session.id "close this").message.id
                do! settle f

                Expect.isTrue
                    (sessionState f session.id
                     |> Option.exists (function
                         | SessionState.WaitingForUser _ -> true
                         | _ -> false))
                    "parked"

                f.host.Close session.id
                do! settle f
                Expect.equal (sessionState f session.id) (Some SessionState.Closed) "closed"

                Expect.equal
                    (sendWhenIdle f session.id "close this").message.id
                    receipt
                    "closed Session keeps its receipt"

                let events = List.ofSeq f.events

                Expect.equal
                    (events |> List.rev |> List.take 2)
                    [ Event.TurnFinished(session.id, receipt); Event.SessionChanged session.id ]
                    "close emits completion after recovery messages and state"
            }

        testCaseTask "close publishes recovery before an inline model cancellation can finish the receipt"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f askSettings

                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let publishedAtCancellation = TaskCompletionSource<Event list>()

                f.model.ReplyAsync(fun _ token ->
                    task {
                        let reply = TaskCompletionSource<AssistantTurn>()

                        use _registration =
                            token.Register(fun () ->
                                publishedAtCancellation.SetResult(List.ofSeq f.events)
                                reply.SetCanceled token)

                        entered.SetResult()
                        return! reply.Task
                    })

                let receipt = (sendWhenIdle f session.id "close this").message.id
                do! entered.Task.WaitAsync within

                // Seed an unpaired call so this close also has task and message recovery events to publish.
                let pending = call "pending" "probe" "{}"

                let issued =
                    f.store.Append(session.id, MessageBody.Assistant(turn "" [ pending ]), DateTimeOffset.UtcNow)

                let record =
                    f.store.CreateTask(
                        session.id,
                        pending,
                        (TaskState.Active ActiveTaskState.Pending),
                        issued.message.id
                    )

                f.events.Clear()

                f.host.Close session.id
                do! settle f

                let events = List.ofSeq f.events
                let result = MessageBody.Result(pending.id, TaskReply.Finished Outcome.Cancelled)

                let settled =
                    events
                    |> List.find (function
                        | Event.TaskChanged {
                                                id = id
                                                state = TaskState.Done Outcome.Cancelled
                                            } -> id = record.id
                        | _ -> false)

                let recovered =
                    events
                    |> List.find (function
                        | Event.MessageAppended stored -> stored.message.body = result
                        | _ -> false)

                let expected = [ settled; recovered; Event.SessionChanged session.id ]
                let finished = List.findIndex ((=) (Event.TurnFinished(session.id, receipt))) events

                for event in expected do
                    Expect.isLessThan
                        (List.findIndex ((=) event) events)
                        finished
                        "recovery publishes before completion"

                let! beforeCancellation = publishedAtCancellation.Task.WaitAsync within
                Expect.equal beforeCancellation expected "the close publishes every recovery event before cancellation"
            }

        testCaseTask "an interrupt sees a scheduled step before the worker can enter"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "should stay queued" [])

                f.host.Bind(
                    s.id,
                    fun settings ->
                        send f s.id "queued before the worker enters"
                        f.host.Interrupt s.id
                        Ok settings
                )
                |> Result.defaultWith failtest

                do! settle f
                Expect.isEmpty f.model.Requests "the scheduled step was cancelled"
                Expect.isTrue (f.store.HasQueued s.id) "the cancelled step did not attach input"
                Expect.contains (f.Bodies s.id) (MessageBody.Notice "Interrupted.") "the interrupt is recorded"
            }

        testCaseTask "interrupting a parked turn pairs its question and leaves queued input alone"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "question" "ask_user" """{"question":"Proceed?"}""" ])
                send f s.id "ask"
                do! settle f

                f.host.SendContext(s.id, Source.System "user-shell", [ Part.Text "queued context" ])
                |> Result.defaultWith failtest
                |> ignore

                Expect.hasLength f.model.Requests 1 "context alone does not start a step"
                f.host.Interrupt s.id
                do! settle f

                Expect.hasLength f.model.Requests 1 "an interrupted turn does not take the queued input"
                Expect.isTrue (f.store.HasQueued s.id) "context stays queued"

                Expect.equal
                    (List.skip 2 (f.Bodies s.id))
                    [
                        MessageBody.Result("question", TaskReply.Finished Outcome.Cancelled)
                        MessageBody.Notice "Interrupted."
                    ]
                    "the cancelled question is paired before the notice"

                f.model.Reply(fun _ -> turn "continued" [])
                send f s.id "continue"
                do! settle f
                Expect.isFalse (f.store.HasQueued s.id) "a new turn attaches the queued context"
            }

        testCaseTask "a suspended turn releases step-idle waiters when its result insert fails"
        <| fun () ->
            task {
                let mutable onDone = ignore

                use f =
                    fixture (fun config ->
                        { config with
                            publish =
                                fun event ->
                                    config.publish event

                                    match event with
                                    | Event.TaskChanged { state = TaskState.Done _ } -> onDone ()
                                    | _ -> ()
                        })

                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"Ready?"}""" ])
                let receipt = (sendWhenIdle f s.id "begin").message.id
                do! settle f
                let prompt = f.store.Tasks s.id |> List.exactlyOne

                f.store.WriteTransaction(fun tx ->
                    StoreSql.execute
                        tx
                        """CREATE TRIGGER reject_result BEFORE INSERT ON messages WHEN NEW.kind='result'
                           BEGIN SELECT RAISE(ABORT, 'result write failed'); END;"""
                        []
                    |> ignore

                    Ok())
                |> Result.defaultWith failtest

                // Respond publishes Done before waking the loop. This waiter already holds turn.settled.
                let mutable waiter = None
                onDone <- fun () -> waiter <- Some(whenStepsIdle f.host f.store (TimeSpan.FromMinutes 1.))
                f.host.Respond(prompt.id, "yes") |> Result.defaultWith failtest
                let! idle = (Option.get waiter).WaitAsync within
                Expect.isTrue idle "the failed insert released the suspended turn"

                match (f.store.Task prompt.id).Value.state with
                | TaskState.Done _ -> ()
                | state -> failtestf "Expected a durable tool outcome, got %O" state

                match (f.store.Head s.id).Value.body with
                | MessageBody.Notice reason ->
                    Expect.stringContains reason "result write failed" "caller sees the failure"
                | body -> failtestf "Expected a fault notice, got %O" body

                Expect.contains f.events (Event.TurnFinished(s.id, receipt)) "the client receipt was released"
                Expect.hasLength f.model.Requests 1 "no model continuation"
            }

        testCaseTask "persistent write failure after tool completion still finishes the client receipt"
        <| fun () ->
            task {
                use f =
                    fixtureWithStore (fun store config ->
                        { config with
                            publish =
                                fun event ->
                                    config.publish event

                                    match event with
                                    | Event.TaskChanged { state = TaskState.Done _ } ->
                                        store.WriteTransaction(fun tx ->
                                            StoreSql.execute tx "PRAGMA query_only=ON" [] |> ignore
                                            Ok())
                                        |> Result.defaultWith failtest
                                    | _ -> ()
                        })

                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"Ready?"}""" ])
                let receipt = (sendWhenIdle f s.id "begin").message.id
                do! settle f
                let prompt = f.store.Tasks s.id |> List.exactlyOne
                f.host.Respond(prompt.id, "yes") |> Result.defaultWith failtest
                do! settle f

                Expect.isTrue
                    (f.events
                     |> Seq.exists (function
                         | Event.SessionFault(id, message) when id = s.id -> message.Contains "readonly"
                         | _ -> false))
                    "the SQLite failure propagated"

                let finished = Event.TurnFinished(s.id, receipt)
                Expect.hasLength (f.events |> Seq.filter ((=) finished)) 1 "the client received completion exactly once"
            }

        testCaseTask "a waiting prompt cannot hide an approved task from step-idle waits"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let finish = signal ()

                use f =
                    fixture (fun c ->
                        let adapter =
                            tool "run" ToolEffect.HostOrExternal Timeout.InfiniteTimeSpan (fun _ cancellation ->
                                task {
                                    entered.SetResult()
                                    do! finish.Task.WaitAsync cancellation
                                    return Outcome.Returned [ Part.Text "finished" ]
                                })

                        { c with
                            toolSnapshot =
                                fun () ->
                                    { c.toolSnapshot () with
                                        adapters = [ adapter ]
                                    }
                        })

                let s = createdIn f askSettings

                f.model.Reply(fun _ -> turn "" [ call "approved" "run" "first"; call "waiting" "run" "second" ])

                send f s.id "two calls"
                do! settle f
                let approved = f.store.Tasks s.id |> List.find (fun t -> t.callId = "approved")
                f.host.Answer(approved.id, true) |> Result.defaultWith failtest
                do! entered.Task.WaitAsync within
                do! eventually (fun () -> not (f.host.IsStepping s.id)) "the loop parks behind the approved task"

                let! idle = whenStepsIdle f.host f.store (TimeSpan.FromMilliseconds 30.)
                Expect.isFalse idle "a running approved call still counts"
                finish.SetResult()
                let! idle = whenStepsIdle f.host f.store within
                Expect.isTrue idle "the remaining user prompt is allowed to stay parked"
                Expect.hasLength f.model.Requests 1 "the waiting prompt keeps the turn suspended"
            }

        testCaseTask "tool admission failures cancel uncommitted prompts and pair every call"
        <| fun () ->
            task {
                for boundary in [ "target"; "scope"; "rules"; "inlineWait"; "assistant event"; "prompt event" ] do
                    let mutable scopes = 0
                    let mutable rules = 0
                    let mutable ran = false
                    let fail name = invalidOp ("failed " + name)

                    use f =
                        fixture (fun c ->
                            let probe =
                                tool "run" ToolEffect.HostOrExternal TimeSpan.Zero (fun _ _ ->
                                    ran <- true
                                    returned "unexpected")

                            { c with
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters =
                                                [
                                                    { probe with
                                                        target =
                                                            fun scope args ->
                                                                if boundary = "target" then
                                                                    fail boundary

                                                                probe.target scope args
                                                        inlineWait =
                                                            fun args ->
                                                                if boundary = "inlineWait" then
                                                                    fail boundary

                                                                probe.inlineWait args
                                                    }
                                                ]
                                        }
                                permissionScope =
                                    fun _ scope _ ->
                                        if boundary = "scope" && Interlocked.Increment(&scopes) = 2 then
                                            fail boundary

                                        Task.FromResult(Ok scope)
                                rules =
                                    fun () ->
                                        if boundary = "rules" && Interlocked.Increment(&rules) = 2 then
                                            fail boundary

                                        Permissions.empty
                                publish =
                                    fun event ->
                                        match event with
                                        | Event.MessageAppended {
                                                                    message = { body = MessageBody.Assistant _ }
                                                                } when boundary = "assistant event" -> fail boundary
                                        | Event.TaskChanged {
                                                                state = (TaskState.Active ActiveTaskState.WaitingForAnswer)
                                                            } when boundary = "prompt event" -> fail boundary
                                        | _ -> c.publish event
                            })

                    let s = createdIn f (settings PermissionMode.Bypass)

                    f.model.Reply(fun _ ->
                        turn
                            ""
                            [
                                call "question" "ask_user" """{"question":"Ready?"}"""
                                call "work" "run" "{}"
                            ])

                    send f s.id "go"
                    do! settle f

                    match List.skip 2 (f.Bodies s.id) with
                    | [ MessageBody.Result("question", TaskReply.Finished question)
                        MessageBody.Result("work", TaskReply.Finished(Outcome.Failed _))
                        MessageBody.Notice reason ] ->
                        Expect.stringContains reason ("failed " + boundary) "the notice names the admission failure"

                        if boundary <> "assistant event" then
                            Expect.equal question Outcome.Cancelled "the waiting prompt was cancelled"
                            let prompt = f.store.Tasks s.id |> List.exactlyOne

                            Expect.equal
                                prompt.state
                                (TaskState.Done Outcome.Cancelled)
                                "the task is cancelled in storage"
                    | actual -> failtestf "Expected paired results and a notice for %s, received %O" boundary actual

                    Expect.isEmpty (f.store.UnfinishedTasks s.id) "no orphaned prompt or task"
                    Expect.isFalse ran "a failed admission cannot run"
                    Expect.hasLength f.model.Requests 1 "the failed turn stops"
            }

        testCaseTask "a concurrent admission failure settles while a started sibling keeps running"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let finish = signal ()

                let adapter =
                    { tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ cancellation ->
                          task {
                              entered.SetResult()
                              do! finish.Task.WaitAsync cancellation
                              return Outcome.Returned [ Part.Text "finished" ]
                          }) with
                        target =
                            fun _ args ->
                                if args = "broken" then
                                    entered.Task.WaitAsync(within).GetAwaiter().GetResult()
                                    invalidOp "broken sibling target"

                                Ok(Target.Path "/work/file")
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot =
                                fun () ->
                                    { c.toolSnapshot () with
                                        adapters = [ adapter ]
                                    }
                        })

                let s = createdIn f askSettings

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "question" "ask_user" """{"question":"Ready?"}"""
                            call "started" "probe" "first"
                            call "failed" "probe" "broken"
                        ])

                send f s.id "go"
                let! idle = whenStepsIdle f.host f.store (TimeSpan.FromSeconds 3.)
                Expect.isTrue idle "the failing admission releases the sibling inline wait"

                let started = f.store.Tasks s.id |> List.find (fun task -> task.callId = "started")

                Expect.equal
                    started.state
                    (TaskState.Active ActiveTaskState.Running)
                    "the started tool still runs as background work"

                match List.skip 2 (f.Bodies s.id) with
                | [ MessageBody.Result("question", TaskReply.Finished Outcome.Cancelled)
                    MessageBody.Result("started", TaskReply.Started(id, _))
                    MessageBody.Result("failed", TaskReply.Finished(Outcome.Failed _))
                    MessageBody.Notice reason ] ->
                    Expect.equal id started.id "the original call keeps its background handle"
                    Expect.stringContains reason "broken sibling target" "the failed call is reported"
                | bodies -> failtestf "Unexpected turn settlement %O" bodies

                f.model.Reply(fun _ -> turn "reported" [])
                finish.SetResult()
                do! settle f
                Expect.equal (notifications (f.Bodies s.id) |> List.map fst) [ started.id ] "the sibling reports once"
            }

        testCaseTask "a failing completion publisher still releases the inline result"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        let adapter =
                            tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ _ -> returned "worked")

                        { c with
                            toolSnapshot =
                                fun () ->
                                    { c.toolSnapshot () with
                                        adapters = [ adapter ]
                                    }
                            publish =
                                fun event ->
                                    match event with
                                    | Event.TaskChanged { state = TaskState.Done _ } -> invalidOp "subscriber failed"
                                    | _ -> c.publish event
                        })

                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "read" "probe" "{}" ])
                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "go"
                do! settle f

                Expect.contains
                    (f.Bodies s.id)
                    (MessageBody.Result("read", TaskReply.Finished(Outcome.Returned [ Part.Text "worked" ])))
                    "the inline waiter received its persisted outcome"

                Expect.hasLength f.model.Requests 2 "the model continued with the result"
                Expect.isFalse (f.host.Busy()) "no task or step is left busy"
            }

        testCaseTask "duplicate sends and a no-op wake cannot report an idle child twice"
        <| fun () ->
            task {
                use f = fixture id
                let parent = createdIn f askSettings
                let child = childOf f parent

                let client =
                    {
                        id = "send"
                        nonInteractive = false
                        digest = "same"
                    }

                let parts = [ Part.Text "child work" ]
                f.model.Reply(fun _ -> turn "child result" [])
                f.model.Reply(fun _ -> turn "parent handled it" [])

                let send () =
                    f.host.Send(child.id, parts, client) |> Result.defaultWith failtest

                let mutable first = None

                f.host.Bind(
                    child.id,
                    fun settings ->
                        first <- Some(send ())
                        Expect.isTrue (send ()).queued "redelivery during the first step requests one rerun"
                        Ok settings
                )
                |> Result.defaultWith failtest

                do! settle f

                let retried = send ()

                Expect.equal
                    (Some retried.message.id)
                    (first |> Option.map (fun first -> first.message.id))
                    "the same request returns its original receipt"

                Expect.isFalse retried.queued "the first request is already attached"

                do! settle f

                let reports =
                    f.Bodies parent.id
                    |> List.choose (function
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session id), _) -> Some id
                        | _ -> None)

                Expect.equal reports [ child.id ] "the completed child reports only once"
                Expect.hasLength f.model.Requests 2 "no replay or redundant parent step"
            }

        testCaseTask "a rejected microcompaction cutoff does not survive failed or interrupted full compaction"
        <| fun () ->
            task {
                for interrupt in [ false; true ] do
                    use f =
                        fixture (fun c ->
                            { c with
                                contextLimits =
                                    fun _ ->
                                        {
                                            window = 1_000L
                                            reservedOutput = 100L
                                            maxInput = None
                                        }
                            })

                    let s = createdIn f { askSettings with tools = Set.empty }

                    seedCompaction f s.id 2_500 |> ignore

                    if interrupt then
                        f.model.Block()
                    else
                        f.model.Fail
                            {
                                kind = ProviderErrorKind.Other
                                message = "summary failed"
                                started = false
                                retryOverride = None
                                retryAfter = None
                            }

                    send f s.id "pending question"

                    if interrupt then
                        do! eventually (fun () -> f.model.Requests.Length = 1) "full compaction is running"
                        f.host.Interrupt s.id

                    do! settle f
                    let expected = Context.estimateInput None 0 [] (f.store.Path s.id)

                    Expect.equal
                        (f.host.ContextBreakdown s.id).Value.estimatedInput
                        expected
                        "the original result remains in the view"
            }

        testCaseTask "same-name saves in one invocation return distinct files and retain their bytes"
        <| fun () ->
            task {
                let adapter =
                    { tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ _ -> returned "") with
                        run =
                            fun context _ _ ->
                                task {
                                    let! files =
                                        [|
                                            for i in 1uy .. 12uy do
                                                yield Task.Run(fun () -> context.save "image.png" [| i |])
                                        |]
                                        |> Task.WhenAll

                                    return
                                        Outcome.Returned(
                                            files
                                            |> Array.map (fun file -> Part.Image(file, "image/png"))
                                            |> List.ofArray
                                        )
                                        |> ToolResult.ofOutcome
                                }
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot =
                                fun () ->
                                    { c.toolSnapshot () with
                                        adapters = [ adapter ]
                                    }
                        })

                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "images" "probe" "{}" ])
                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "get images"
                do! settle f

                let paths =
                    f.Bodies s.id
                    |> List.pick (function
                        | MessageBody.Result("images", TaskReply.Finished(Outcome.Returned parts)) ->
                            parts
                            |> List.choose (function
                                | Part.Image(FileRef path, _) -> Some path
                                | _ -> None)
                            |> Some
                        | _ -> None)

                Expect.equal (Set.ofList paths |> Set.count) 12 "each save reserves its own name"

                let contents =
                    paths
                    |> List.map (fun path -> File.ReadAllBytes(Path.Combine(f.store.SessionDirectory s.id, path)))

                Expect.equal contents [ for i in 1uy .. 12uy -> [| i |] ] "no image has overwritten another"
            }

        testCaseTask "closing a running task publishes the settled task and paired result"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let adapter =
                    tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ cancellation ->
                        task {
                            entered.SetResult()
                            do! Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                            return Outcome.Cancelled
                        })

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot =
                                fun () ->
                                    { c.toolSnapshot () with
                                        adapters = [ adapter ]
                                    }
                        })

                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "closing" "probe" "{}" ])
                send f s.id "go"
                do! entered.Task.WaitAsync within
                f.host.Close s.id
                do! settle f

                let outcome = Outcome.Unknown "The Session closed before this task finished."
                let result = MessageBody.Result("closing", TaskReply.Finished outcome)
                Expect.contains (f.Bodies s.id) result "close pairs the in-flight tool"

                Expect.isTrue
                    (f.events
                     |> Seq.exists (function
                         | Event.TaskChanged { state = TaskState.Done actual } when actual = outcome -> true
                         | _ -> false))
                    "the closed task state is published"

                Expect.isTrue
                    (f.events
                     |> Seq.exists (function
                         | Event.MessageAppended message when message.message.body = result -> true
                         | _ -> false))
                    "the paired result is published"

                Expect.isError
                    (f.host.SendContext(s.id, Source.System "user-shell", [ Part.Text "late" ]))
                    "a closed Session rejects context-only input"
            }

        testCaseTask "rendering instructions leaves the host gate available to another Session"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let release =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun c ->
                        { c with
                            instructions =
                                fun _ ->
                                    entered.SetResult()
                                    release.Task.WaitAsync(within).GetAwaiter().GetResult()
                                    "instructions"
                        })

                let s = createdIn f askSettings
                let other = createdIn f askSettings
                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "go"
                do! entered.Task.WaitAsync within

                try
                    let accepted =
                        Task.Run(fun () ->
                            f.host.SendContext(other.id, Source.System "user-shell", [ Part.Text "other context" ]))

                    let! result = accepted.WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.isOk result "admission is independent of instruction I/O"
                finally
                    release.SetResult()

                do! settle f
            }
    ]

let yieldTests =
    let park =
        { tool "probe" ToolEffect.ReadOnly within (fun _ _ -> returned "posted") with
            run =
                fun context _ _ ->
                    context.yieldTurn ()
                    returned "posted" |> ToolResult.fromTask
        }

    let failed =
        tool "slow" ToolEffect.ReadOnly within (fun _ _ -> Task.FromResult(Outcome.Failed "sibling failed"))

    let run =
        tool "run" ToolEffect.HostOrExternal within (fun _ _ -> returned "approved")

    testList
        "tool yield/integration"
        [
            testCaseTask "successful tools commit a paired result and release isolated input before the next turn"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ park ]
                                        }
                            })

                    let s = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        { turn "" [ call "park" "probe" "{}" ] with
                            parts = []
                        })

                    send f s.id "coordinate"

                    do! settle f
                    Expect.hasLength f.model.Requests 1 "yield does not call the model again"
                    Expect.equal (sessionState f s.id) (Some SessionState.Idle) "the Session is idle"


                    let result =
                        MessageBody.Result("park", TaskReply.Finished(Outcome.Returned [ Part.Text "posted" ]))

                    Expect.equal (List.last (f.Bodies s.id)) result "the paired result is durable"
                    f.model.Reply(fun _ -> turn "side answer" [])

                    let! answer =
                        f.host.SideQuestion(s.id, "why was this posted?", CancellationToken.None)

                    Expect.equal answer (Ok "side answer") "a completed yielded result permits a side question"
                    Expect.equal (List.last (f.Bodies s.id)) result "the yielded head stays idle"

                    Expect.equal
                        (Seq.last f.events)
                        (Event.SessionChanged s.id)
                        "settlement precedes the final state event"

                    f.model.Reply(fun request ->
                        match List.rev request.messages with
                        | input :: prior :: _ ->
                            Expect.equal
                                input.body
                                (MessageBody.Input(Source.User, [ Part.Text "worker replied" ]))
                                "new input"

                            Expect.equal prior.body result "the new input follows the result"
                        | _ -> failtest "missing input and result"

                        turn "finished" [])

                    send f s.id "worker replied"
                    do! settle f

                    Expect.hasLength
                        f.model.Requests
                        3
                        "new input starts exactly one model step after the side question"

                    Expect.equal (lastText (List.rev (f.Bodies s.id))) (Some "finished") "new input completed"
                }
            testCaseTask "inputs queued before the first step do not rerun a yielded turn"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ park ]
                                        }
                            })

                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "" [ call "park" "probe" "{}" ])

                    f.host.Bind(
                        s.id,
                        fun settings ->
                            send f s.id "first"
                            send f s.id "second"
                            Ok settings
                    )
                    |> Result.defaultWith failtest

                    do! settle f
                    let request = List.exactlyOne f.model.Requests

                    Expect.equal
                        (request.messages |> List.map _.body)
                        [
                            MessageBody.Input(Source.User, [ Part.Text "first" ])
                            MessageBody.Input(Source.User, [ Part.Text "second" ])
                        ]
                        "both inputs are handled by the first step"

                    Expect.hasLength
                        (f.events |> Seq.filter ((=) (Event.SessionChanged s.id)) |> Seq.toList)
                        1
                        "attaching input consumes its pending wake"
                }
            testCaseTask "input attached before a yielding continuation does not wake it again"
            <| fun () ->
                task {
                    let read = tool "slow" ToolEffect.ReadOnly within (fun _ _ -> returned "read")

                    use f =
                        fixture (fun c ->
                            { c with
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ read; park ]
                                        }
                            })

                    let s = createdIn f askSettings

                    f.model.ReplyAsync(fun _ token ->
                        task {
                            do! f.release.Task.WaitAsync token
                            return turn "" [ call "read" "slow" "{}" ]
                        })

                    f.model.Reply(fun _ -> turn "" [ call "park" "probe" "{}" ])
                    send f s.id "first"
                    do! eventually (fun () -> f.model.Requests.Length = 1) "the first step entered"
                    send f s.id "queued during the first step"
                    f.release.SetResult()
                    do! settle f

                    Expect.hasLength f.model.Requests 2 "the second step yields"

                    Expect.equal
                        (List.last f.model.Requests |> _.messages |> List.last |> _.body)
                        (MessageBody.Input(Source.User, [ Part.Text "queued during the first step" ]))
                        "the second step handles the queued input"

                    Expect.hasLength
                        (f.events |> Seq.filter ((=) (Event.SessionChanged s.id)) |> Seq.toList)
                        1
                        "the continuation consumes the wake before yielding"
                }
            testCaseTask "input queued during a yielding step wakes the Session after settlement"
            <| fun () ->
                task {
                    let yielding =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let park =
                        { park with
                            run =
                                fun context _ token ->
                                    task {
                                        context.yieldTurn ()
                                        yielding.SetResult()
                                        do! release.Task.WaitAsync token
                                        return ToolResult.ofOutcome (Outcome.Returned [ Part.Text "posted" ])
                                    }
                        }

                    use f =
                        fixture (fun c ->
                            { c with
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ park ]
                                        }
                            })

                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "" [ call "park" "probe" "{}" ])
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f s.id "first"
                    do! yielding.Task.WaitAsync within
                    send f s.id "queued during yield"
                    release.SetResult()
                    do! settle f

                    Expect.hasLength f.model.Requests 2 "the new input starts exactly one more step"

                    Expect.equal
                        (List.last f.model.Requests
                         |> _.messages
                         |> List.rev
                         |> List.take 2
                         |> List.map _.body)
                        [
                            MessageBody.Input(Source.User, [ Part.Text "queued during yield" ])
                            MessageBody.Result("park", TaskReply.Finished(Outcome.Returned [ Part.Text "posted" ]))
                        ]
                        "the new input attaches after the paired tool result"
                }
            testCaseTask "a concurrent failure or denial takes precedence over a sibling's yield"
            <| fun () ->
                task {
                    for denied in [ false; true ] do
                        use f =
                            fixture (fun c ->
                                let deny = if denied then [ { tool = "slow"; pattern = None } ] else []

                                { c with
                                    toolSnapshot =
                                        fun () ->
                                            { c.toolSnapshot () with
                                                adapters = [ park; failed ]
                                            }
                                    rules = fun () -> { Permissions.empty with deny = deny }
                                })

                        let s = createdIn f askSettings
                        f.model.Reply(fun _ -> turn "" [ call "park" "probe" "{}"; call "sibling" "slow" "{}" ])
                        f.model.Reply(fun _ -> turn "handled" [])
                        send f s.id "coordinate"
                        do! settle f
                        Expect.hasLength f.model.Requests 2 "the model sees the sibling failure"

                        let body = f.model.Requests[1].messages |> List.map _.body

                        Expect.isTrue
                            (hasResult
                                "sibling"
                                (function
                                | TaskReply.Finished(Outcome.Denied _) -> denied
                                | TaskReply.Finished(Outcome.Failed "sibling failed") -> not denied
                                | _ -> false)
                                body)
                            "the exact sibling outcome was attached"
                }
            for permission in [ true; false ] do
                let sibling = if permission then "approval" else "ask_user"

                testCaseTask $"a successful sibling yield survives %s{sibling} suspension"
                <| fun () ->
                    task {
                        use f =
                            fixture (fun c ->
                                { c with
                                    toolSnapshot =
                                        fun () ->
                                            { c.toolSnapshot () with
                                                adapters = [ park; run ]
                                            }
                                })

                        let s = createdIn f askSettings

                        let blocking =
                            if permission then
                                call "sibling" "run" "external"
                            else
                                call "sibling" "ask_user" """{"question":"Continue?"}"""

                        f.model.Reply(fun _ -> turn "" [ call "park" "probe" "{}"; blocking ])

                        send f s.id "coordinate"

                        do! settle f
                        Expect.hasLength f.model.Requests 1 "the sibling suspends the tool turn"

                        let waiting = f.store.Tasks s.id |> List.find (fun t -> t.callId = "sibling")

                        if permission then
                            Expect.equal
                                waiting.state
                                ((TaskState.Active(ActiveTaskState.WaitingForPermission(Some "/work"))))
                                "approval is pending"

                            f.host.Answer(waiting.id, true) |> Result.defaultWith failtest
                        else
                            Expect.equal
                                waiting.state
                                (TaskState.Active ActiveTaskState.WaitingForAnswer)
                                "the question is pending"

                            f.host.Respond(waiting.id, "approved") |> Result.defaultWith failtest

                        do! settle f
                        Expect.hasLength f.model.Requests 1 "settlement yields without a second model request"
                        Expect.equal (sessionState f s.id) (Some SessionState.Idle) "the Session becomes idle"


                        let bodies = f.Bodies s.id

                        Expect.isTrue
                            (hasResult "park" ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "posted" ]))) bodies)
                            "the yielding tool's paired result is durable"

                        Expect.isTrue
                            (hasResult
                                "sibling"
                                (function
                                | TaskReply.Finished(Outcome.Returned parts) ->
                                    parts
                                    |> List.exists (function
                                        | Part.Text text -> text.Contains "approved"
                                        | _ -> false)
                                | _ -> false)
                                bodies)
                            "the sibling's paired result is durable"
                    }
        ]

let retirementTests =
    testCaseTask "retired adapters drain while suspended, approved, and running in the background"
    <| fun () ->
        task {
            for waiting in [ true; false ] do
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let release =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let adapter =
                    { tool "run" ToolEffect.HostOrExternal TimeSpan.Zero (fun _ cancellation ->
                          task {
                              entered.SetResult()
                              do! release.Task.WaitAsync cancellation
                              return Outcome.Returned [ Part.Text "retired adapter finished" ]
                          }) with
                        source = ToolSource.External("fixture", "MCP (fixture)")
                    }

                let mutable catalog = ToolSnapshot.defaults [ adapter ]

                use f =
                    fixture (fun config ->
                        { config with
                            toolSnapshot = fun () -> catalog
                        })

                let mode =
                    if waiting then
                        PermissionMode.Default
                    else
                        PermissionMode.Bypass

                let session = createdIn f (settings mode)
                f.model.Reply(fun _ -> turn "" [ call "retire" adapter.spec.name "{}" ])
                f.model.Reply(fun _ -> turn "after tool" [])
                f.model.Reply(fun _ -> turn "after completion" [])
                send f session.id "start tool"

                if waiting then
                    do! settle f
                    Expect.isFalse entered.Task.IsCompleted "the tool requires approval"
                else
                    do!
                        eventually
                            (fun () ->
                                f.Bodies session.id
                                |> List.exists (function
                                    | MessageBody.Result("retire", TaskReply.Started _) -> true
                                    | _ -> false))
                            "the in-flight call moved to the background"

                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the tool no longer has an active model step"

                let drained, _ =
                    f.host.ReplaceToolSnapshot([ adapter.spec ], fun () -> catalog <- { catalog with adapters = [] })

                Expect.isFalse drained.IsCompleted "the retired mount stays live"

                if waiting then
                    let prompt = f.store.Tasks session.id |> List.exactlyOne
                    f.host.Answer(prompt.id, true) |> Result.defaultWith failtest

                do! entered.Task.WaitAsync within
                Expect.isFalse drained.IsCompleted "the running call still owns the mount"
                release.SetResult()
                do! drained.WaitAsync within
                do! settle f
                let finished = f.store.Tasks session.id |> List.exactlyOne

                Expect.equal
                    finished.state
                    (TaskState.Done(Outcome.Returned [ Part.Text "retired adapter finished" ]))
                    "tool finished on its original adapter"
        }
