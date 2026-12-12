module internal Galatea.Agent.HostE2eTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let runCrashHost directory =
    use store = Store.Open directory
    let model = FakeModel()

    let probe =
        tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ cancellation ->
            task {
                do! Task.Delay(Timeout.Infinite, cancellation)
                return Outcome.Cancelled
            })

    model.Reply(fun _ -> turn "delegating" [ call "spawn" "agent_spawn" """{"prompt":"make progress"}""" ])

    let respond (request: ModelRequest) =
        match (List.last request.messages).body with
        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) ->
            turn "child checkpoint" [ call "effect" "probe" "{}" ]
        | _ -> turn "waiting for child" []

    model.Reply respond
    model.Reply respond

    use host =
        Host.Start(store, HostConfig.defaults store (fun _ -> model.Adapter) [ probe ])

    let parent =
        host.CreateSession(store, settings PermissionMode.Bypass, id = SessionId "parent")
        |> Result.defaultWith failtest

    host.Send(parent.id, [ Part.Text "start" ])
    |> Result.defaultWith failtest
    |> ignore

    let ready () =
        store.DirectChildren parent.id
        |> List.exists (fun child ->
            (store.Tasks child.id
             |> List.exists (fun t -> t.name = "probe" && t.state = (TaskState.Active ActiveTaskState.Running)))
            && (store.UnfinishedTasks parent.id).IsEmpty
            && (store.RecoveryCandidates() |> List.map _.id) = [ child.id ]
            && hasResult
                "spawn"
                (function
                | TaskReply.Finished(Outcome.Returned _) -> true
                | _ -> false)
                (store.Path parent.id |> List.map _.body))

    if not (SpinWait.SpinUntil(ready, within)) then
        failtest "crash host did not reach the expected durable checkpoint"

    Console.WriteLine "ready"
    Thread.Sleep(TimeSpan.FromSeconds 30.)
    1

let private partsText parts =
    parts
    |> List.choose (function
        | Part.Text text -> Some text
        | _ -> None)
    |> String.concat "\n"

let private fixtureWithPausedAcquisition (preparing: TaskCompletionSource<unit>) (release: TaskCompletionSource<unit>) =
    fixtureWithStore (fun store config ->
        { config with
            worktrees.discard =
                fun wt ->
                    task {
                        do! Task.Yield()

                        return
                            store.MarkUnclaimedWorktreeForReclaim(wt.id, config.clock ())
                            |> Result.map (fun () ->
                                Expect.isTrue (store.RemoveReclaimedWorktree wt.id) "registration reclaimed")
                    }
            worktrees.acquire =
                fun child repo lease token ->
                    preparing.SetResult()
                    release.Task.WaitAsync(within).GetAwaiter().GetResult()
                    acquireWorktree store child repo (Some lease) token
        })

let private fixtureWithPausedReclaim (entered: TaskCompletionSource<unit>) (release: TaskCompletionSource<unit>) =
    fixture (fun config ->
        { config with
            worktrees.seal = fun _ _ -> Task.FromResult(Ok { diffSummary = None; clean = false })
            worktrees.reclaim =
                fun _ _ ->
                    task {
                        entered.SetResult()
                        do! release.Task.WaitAsync within
                        return Ok()
                    }
        })

let private crashRecoveryTest =
    testCaseTask "after a host crash the parent inspects, reads, and resumes its child"
    <| fun () ->
        task {
            let directory =
                Path.Combine(Path.GetTempPath(), "galatea-crash-" + Guid.NewGuid().ToString("N"))

            try
                let parentId = SessionId "parent"
                let currentSettings = settings PermissionMode.Bypass

                let clean, cleanLog =
                    use store = Store.Open directory

                    let clean =
                        store.CreateSession(currentSettings, SessionLineage.Root None, None, DateTimeOffset.UnixEpoch)
                        |> Result.defaultWith failtest

                    clean, store.Log clean.id

                let start =
                    ProcessStartInfo("dotnet", UseShellExecute = false, RedirectStandardOutput = true)

                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Galatea.Agent.Tests.dll"))
                start.ArgumentList.Add "--crash-host"
                start.ArgumentList.Add directory
                use crashHost = new Process(StartInfo = start)
                Expect.isTrue (crashHost.Start()) "start a separate host process"

                try
                    let! ready = crashHost.StandardOutput.ReadLineAsync().WaitAsync within
                    Expect.equal ready "ready" "both effects started and the parent received its handle"
                finally
                    if not crashHost.HasExited then
                        crashHost.Kill(entireProcessTree = true)

                do! crashHost.WaitForExitAsync().WaitAsync within
                use store = Store.Open directory
                let child = store.DirectChildren parentId |> List.exactlyOne

                let childTask =
                    store.Tasks child.id
                    |> List.find (fun t -> t.name = "probe" && t.state = (TaskState.Active ActiveTaskState.Running))

                Expect.equal
                    (store.RecoveryCandidates() |> List.map _.id)
                    [ child.id ]
                    "only the interrupted Session needs recovery"

                let parentModel, childModel = FakeModel(), FakeModel()

                let adapter request emit cancellation =
                    let model =
                        if
                            request.messages
                            |> List.exists (fun message ->
                                match message.body with
                                | MessageBody.Input(Source.Peer(PeerOrigin.Session source), _) -> source = parentId
                                | _ -> false)
                        then
                            childModel
                        else
                            parentModel

                    model.Adapter.stream request emit cancellation

                let effect =
                    tool "probe" ToolEffect.ReadOnly within (fun _ _ -> failtest "the interrupted effect was replayed")

                use host =
                    recoverHost (store, HostConfig.defaults store (fun _ -> { stream = adapter }) [ effect ])

                Expect.isTrue child.autoClose "the interrupted researcher was one-shot"
                Expect.isFalse (store.Session child.id).Value.closed "startup leaves the researcher available for retry"

                let guidance =
                    $"The host stopped before child Session %s{sessionText child.id} finished. Its final answer is unknown. Use session_query to inspect its messages and tasks, then resume with agent_send or close it with agent_manage."

                Expect.equal
                    (store.Task childTask.id).Value.state
                    (TaskState.Done(Outcome.Unknown Recovery.interrupted))
                    "the child's in-flight effect becomes unknown"

                let parentPath () = store.Path parentId |> List.map _.body

                Expect.contains
                    (parentPath ())
                    (MessageBody.Input(Source.Peer(PeerOrigin.Session child.id), [ Part.Text guidance ]))
                    "the parent sees the recovery notification"

                let recoveredLogs = store.Log parentId, store.Log child.id

                do
                    use again =
                        Host.Start(store, HostConfig.defaults store (fun _ -> { stream = adapter }) [ effect ])

                    Expect.equal
                        (store.Log parentId, store.Log child.id)
                        recoveredLogs
                        "second restart is idempotent after tool recovery"

                Expect.equal (store.Log clean.id) cleanLog "startup leaves clean Sessions untouched"
                Expect.isEmpty (store.RecoveryCandidates()) "startup clears both repaired Sessions"
                Expect.isFalse (host.Busy()) "startup never wakes either Session"
                Expect.isEmpty parentModel.Requests "parent did not auto-resume"
                Expect.isEmpty childModel.Requests "child did not auto-resume"

                let result id (request: ModelRequest) =
                    request.messages
                    |> List.pick (fun message ->
                        match message.body with
                        | MessageBody.Result(callId, TaskReply.Finished outcome) when callId = id ->
                            Some(historyText outcome)
                        | _ -> None)

                parentModel.Reply(fun _ ->
                    turn
                        "find child"
                        [
                            call
                                "inspect"
                                "session_query"
                                (sqlCall "SELECT id FROM sessions WHERE parent_id = $session_id")
                        ])

                parentModel.Reply(fun request ->
                    let target =
                        (result "inspect" request |> historyRows).[0].[0].GetString() |> nonNull

                    Expect.equal target (sessionText child.id) "query yields the persisted child ID"

                    let arguments =
                        sqlCall
                            $"SELECT body FROM messages WHERE session_id = '%s{target}' AND contains_ci(body, 'child checkpoint')"

                    turn "read child progress" [ call "read" "session_query" arguments ])

                parentModel.Reply(fun request ->
                    Expect.stringContains
                        (result "read" request)
                        "child checkpoint"
                        "reads the child's stored progress"

                    let target = sessionText child.id

                    let arguments =
                        $"""{{"session":"{target}","message":"finish from your checkpoint"}}"""

                    turn "resume child" [ call "resume" "agent_send" arguments ])

                childModel.Reply(fun request ->
                    Expect.equal
                        (List.last request.messages).body
                        (MessageBody.Input(
                            Source.Peer(PeerOrigin.Session parentId),
                            [ Part.Text "finish from your checkpoint" ]
                        ))
                        "the child receives the follow-up"

                    turn "child completed after restart" [])

                let childReport =
                    MessageBody.Input(
                        Source.Peer(PeerOrigin.Session child.id),
                        [ Part.Text "child completed after restart" ]
                    )

                let respond (request: ModelRequest) =
                    if request.messages |> List.exists (fun message -> message.body = childReport) then
                        turn "verified child report" []
                    else
                        turn "awaiting resumed child" []

                parentModel.Reply respond
                parentModel.Reply respond

                host.Send(parentId, [ Part.Text "check and continue" ])
                |> Result.defaultWith failtest
                |> ignore

                do!
                    eventually
                        (fun () -> lastText (List.rev (parentPath ())) = Some "verified child report")
                        "the parent consumes the resumed child's final answer"

                let! idle = host.WhenIdle within
                Expect.isTrue idle "resumed work finished"
                Expect.hasLength childModel.Requests 1 "child ran only the follow-up turn"
                Expect.contains (parentPath ()) childReport "the child delivers its final answer back to the parent"
                Expect.hasLength (store.Tasks child.id) 1 "the interrupted effect was never recreated"
                Expect.isEmpty (store.RecoveryCandidates()) "normal loop completion clears the recovery flags"
            finally
                if Directory.Exists directory then
                    Directory.Delete(directory, true)
        }

let tests =
    testList
        "e2e"
        [
            crashRecoveryTest
            testCaseTask "instruction snapshots are evicted for idle Sessions when the cache fills"
            <| fun () ->
                task {
                    let instructions = ref "original"

                    use f =
                        fixture (fun config ->
                            { config with
                                instructions = fun _ -> instructions.Value
                            })

                    let defaults = askSettings
                    let first = createdIn f defaults

                    let sendAndWait id =
                        f.model.Reply(fun _ -> turn "done" [])
                        send f id "go"
                        settle f

                    do! sendAndWait first.id
                    instructions.Value <- "updated"
                    do! sendAndWait first.id

                    Expect.equal (f.model.Requests |> List.last |> _.instructions) "original" "the prefix stays frozen"

                    for _ in 1..256 do
                        let session = createdIn f defaults
                        do! sendAndWait session.id

                    do! sendAndWait first.id

                    Expect.equal
                        (f.model.Requests |> List.last |> _.instructions)
                        "updated"
                        "the evicted prefix is rebuilt"
                }

            testCaseTask "a message produces one model step and the Session goes idle"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "hello back" [])
                    send f s.id "hello"
                    do! settle f

                    Expect.equal
                        (f.Bodies s.id)
                        [
                            MessageBody.Input(Source.User, [ Part.Text "hello" ])
                            MessageBody.Assistant(turn "hello back" [])
                        ]
                        "conversation"

                    Expect.isTrue
                        (f.events
                         |> Seq.exists (function
                             | Event.Delta(_, _, false, "delta") -> true
                             | _ -> false))
                        "deltas are published"

                    Expect.equal (f.store.Session s.id).Value.spent.output 10L "spend is recorded"
                }

            testCaseTask "a tool finishing within its inline wait answers in the same step"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "probing" [ call "c1" "probe" "a" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"
                    do! settle f

                    let bodies = f.Bodies s.id

                    Expect.isTrue
                        (hasResult "c1" ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "probed a" ]))) bodies)
                        "inline result"

                    Expect.equal (lastText (List.rev bodies)) (Some "done") "model saw the result and answered"
                    let output = Path.Combine(f.store.SessionDirectory s.id, "tasks")

                    Expect.isTrue
                        (Directory.GetFiles(output)
                         |> Array.exists (fun path -> File.ReadAllText(path) = "output line\n"))
                        "output streamed to a file"
                }

            testCaseTask "a slow tool continues in the background and its completion wakes the Session"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "starting" [ call "c1" "slow" "" ])
                    f.model.Reply(fun _ -> turn "waiting for it" [])
                    f.model.Reply(fun _ -> turn "it finished" [])
                    send f s.id "go"

                    do!
                        eventually
                            (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "waiting for it")
                            "step ended while the task runs"

                    Expect.isTrue
                        (hasResult
                            "c1"
                            (function
                            | TaskReply.Started _ -> true
                            | _ -> false)
                            (f.Bodies s.id))
                        "call answered with a task handle"

                    f.release.SetResult()

                    do!
                        eventually
                            (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "it finished")
                            "woken by completion"

                    do! settle f

                    let offered (request: ModelRequest) =
                        request.tools |> List.exists (fun spec -> spec.name = BuiltInTool.TaskStop)

                    Expect.equal (List.map offered f.model.Requests) [ false; true; false ] "task_stop follows slow"
                    let notes = notifications (f.Bodies s.id)
                    Expect.hasLength notes 1 "one notification"

                    Expect.stringContains (partsText (snd notes.Head)) "slow done" "notification carries the result"
                }

            testCaseTask "task_stop follows direct child tasks without refreshing instructions or trusting stale usage"
            <| fun () ->
                task {
                    let mutable prefix = "original"

                    use f =
                        fixture (fun config ->
                            { config with
                                instructions = fun _ -> prefix
                            })

                    let root = createdIn f askSettings
                    let child = childOf f root
                    let unrelated = createdIn f askSettings
                    let preview id = (f.host.PreviewRequest id).Value

                    let offered (request: ModelRequest) =
                        request.tools |> List.exists (fun spec -> spec.name = BuiltInTool.TaskStop)

                    let check expected anchored =
                        let view = preview root.id
                        Expect.equal (offered view.request) expected "only currently stoppable tasks"
                        Expect.isTrue view.frozen "prefix stays frozen"
                        Expect.equal view.request.instructions "original" "no instruction reload"
                        Expect.equal view.anchored anchored "reported usage matches this tool list"

                    f.model.Reply(fun _ -> turn "ready" [])
                    send f root.id "before"
                    do! settle f
                    prefix <- "changed"
                    check false true

                    let pending =
                        f.store.CreateTask(
                            child.id,
                            call "child" "slow" "{}",
                            TaskState.Active ActiveTaskState.Running,
                            (f.store.Append(child.id, MessageBody.Notice "working", DateTimeOffset.UtcNow)).message.id
                        )

                    check true false
                    Expect.isTrue (offered (preview child.id).request) "child can stop its own task"
                    Expect.isFalse (offered (preview unrelated.id).request) "other roots cannot stop it"
                    f.model.Reply(fun _ -> turn "running" [])
                    send f root.id "during"
                    do! settle f
                    check true true

                    f.store.SetTaskState(pending.id, TaskState.Done(Outcome.Returned []), DateTimeOffset.UtcNow)
                    |> ignore

                    check false false

                    let (TaskId target) = pending.id
                    f.model.Reply(fun _ -> turn "" [ call "late" "task_stop" $"""{{"task":"{target}"}}""" ])
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f root.id "after"
                    do! settle f
                    check false true
                    Expect.equal (List.map offered f.model.Requests) [ false; true; false; false ] "actual schemas"

                    Expect.isTrue
                        (f.Bodies root.id
                         |> hasResult "late" (function
                             | TaskReply.Finished(Outcome.Failed reason) ->
                                 reason.StartsWith("No task with that ID", StringComparison.Ordinal)
                             | _ -> false))
                        "late calls reach the ownership check"
                }

            testCaseTask "stopping a background task reports an unknown result"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "starting" [ call "c1" "slow" "" ])
                    f.model.Reply(fun _ -> turn "running" [])
                    send f s.id "go"

                    do! eventually (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "running") "task running"

                    let running = f.store.Tasks s.id |> List.exactlyOne
                    let (TaskId target) = running.id
                    f.model.Reply(fun _ -> turn "" [ call "c2" "task_stop" $"""{{"task":"{target}"}}""" ])
                    // The report can attach with the stop result or start one more step.
                    f.model.Reply(fun _ -> turn "noted the stop" [])
                    f.model.Reply(fun _ -> turn "noted the stop" [])
                    send f s.id "stop it"

                    do!
                        eventually
                            (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "noted the stop")
                            "stop notifies"

                    do! settle f

                    Expect.isTrue
                        (f.Bodies s.id
                         |> hasResult "c2" ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "Stop requested." ]))))
                        "the task_stop call requests the stop"

                    Expect.hasLength (notifications (f.Bodies s.id)) 1 "one stop report"

                    Expect.equal
                        (f.store.Task running.id).Value.state
                        (TaskState.Done(Outcome.Unknown "Stopped before it finished."))
                        "stopped task outcome"
                }

            testCaseTask "an undecided command parks and returns its approved outcome as the original result"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "make" ])
                    f.model.Reply(fun _ -> turn "after approval" [])
                    send f s.id "build it"
                    do! settle f

                    let prompt =
                        f.events
                        |> Seq.tryPick permissionPrompt
                        |> Option.defaultWith (fun () -> failtest "no permission prompt")

                    let waiting =
                        (TaskState.Active(ActiveTaskState.WaitingForPermission s.settings.directory))

                    Expect.equal prompt.state waiting "task waits in the reviewed directory"
                    Expect.equal f.model.Requests.Length 1 "the permission prompt parks the model loop"
                    Expect.isFalse (f.host.IsStepping s.id) "the host released the model step"
                    Expect.isEmpty (notifications (f.Bodies s.id)) "no background notification while parked"

                    let failure =
                        f.host.Answer(prompt.id, true, beforeApprove = (fun () -> Error "Could not save the rule."))

                    Expect.equal failure (Error "Could not save the rule.") "approval reports the persistence failure"

                    Expect.equal (f.store.Task prompt.id).Value.state waiting "failed save leaves the prompt open"

                    Expect.isOk (f.host.Answer(prompt.id, true)) "approval accepted"

                    do!
                        eventually
                            (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "after approval")
                            "settlement wakes the model"

                    do! settle f

                    Expect.isTrue
                        (hasResult
                            "c1"
                            ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "ran make" ])))
                            (f.Bodies s.id))
                        "the approved command returned to its original call"

                    Expect.isEmpty (notifications (f.Bodies s.id)) "approval sends no background notification"
                }

            testCaseTask "approval refuses a working directory changed outside the host"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "make" ])
                    f.model.Reply(fun _ -> turn "denied" [])
                    send f s.id "build it"
                    do! settle f

                    let prompt = f.store.Tasks s.id |> List.exactlyOne

                    f.store.UpdateSession(
                        s.id,
                        fun current ->
                            { current with
                                settings =
                                    { current.settings with
                                        workspace = Workspace.Dir("/other", WorkspaceAccess.ReadWrite)
                                    }
                            }
                    )
                    |> ignore

                    Expect.isError
                        (f.host.Answer(
                            prompt.id,
                            true,
                            beforeApprove = (fun () -> failtest "a stale approval cannot save rules")
                        ))
                        "stale approval is refused"

                    Expect.equal (f.store.Task prompt.id).Value.state prompt.state "the prompt remains open"
                    Expect.isOk (f.host.Answer(prompt.id, false)) "the user can still deny the call"
                    do! settle f
                    Expect.isNone (f.store.Task prompt.id).Value.startedAt "the tool was never started"
                }

            testCaseTask "denying a prompt reports the denial without running the tool"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "rm -rf x" ])
                    f.model.Reply(fun _ -> turn "understood" [])
                    send f s.id "clean"
                    do! settle f

                    let prompt = f.events |> Seq.pick permissionPrompt

                    Expect.isOk (f.host.Answer(prompt.id, false)) "denial accepted"

                    do!
                        eventually
                            (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "understood")
                            "denial wakes the model"

                    do! settle f

                    Expect.equal
                        (f.store.Task prompt.id).Value.state
                        (TaskState.Done(Outcome.Denied "The user denied this call."))
                        "denied"
                }

            testCaseTask "protected reads prompt the root and refuse its child without asking Auto"
            <| fun () ->
                task {
                    let reviews = ConcurrentQueue<Target>()

                    let reader =
                        { tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun path _ -> returned path) with
                            target = fun _ path -> Ok(Target.Path path)
                        }

                    use f =
                        fixtureWithStore (fun store c ->
                            { c with
                                model = fun _ -> commandModel ignore
                                toolSnapshot = fun () -> ToolSnapshot.defaults [ reader ]
                                permissionScope =
                                    fun _ scope _ ->
                                        Task.FromResult(
                                            Ok
                                                { scope with
                                                    home = "/work"
                                                    deniedPaths = [ "/work/.ssh"; "/outside/.netrc"; store.Directory ]
                                                }
                                        )
                                classifier =
                                    Some(fun request _ ->
                                        reviews.Enqueue request.subject.target
                                        Task.FromResult(Ok(Verdict.Allow, Usage.zero)))
                            })

                    let root = createdIn f (settings PermissionMode.Default)
                    let child = childOf f root

                    let protectedCalls =
                        [
                            call "inside" "probe" "/work/.ssh/identity"
                            call "outside" "probe" "/outside/.netrc"
                            call "data" "probe" (Path.Combine(f.directory, "config.json"))
                        ]

                    invoke f root protectedCalls
                    do! settle f
                    let prompts = f.events |> Seq.choose permissionPrompt |> List.ofSeq
                    Expect.hasLength prompts protectedCalls.Length "each root call needs a human decision"

                    let own = Path.Combine(f.store.SessionDirectory child.id, "files", "out")
                    invoke f child (call "owned" "probe" own :: protectedCalls)
                    do! settle f

                    for request in protectedCalls do
                        Expect.equal
                            (outcomeOf f child request.id)
                            (Outcome.Denied "Child Sessions cannot read protected data.")
                            "a child cannot ask for a protected read"

                    Expect.equal (outcomeOf f child "owned") (Outcome.Returned [ Part.Text own ]) "child's own file"

                    for mode in [ PermissionMode.Plan; PermissionMode.Default; PermissionMode.Bypass ] do
                        let child = childOf f (createdIn f (settings mode))
                        invoke f child [ protectedCalls.Head ]
                        do! settle f

                        Expect.equal
                            (outcomeOf f child protectedCalls.Head.id)
                            (Outcome.Denied "Child Sessions cannot read protected data.")
                            $"protected child read in %O{mode}"

                    Expect.isEmpty reviews "even the out-of-workspace target skipped the classifier"

                    for prompt in prompts do
                        Expect.isOk (f.host.Answer(prompt.id, true)) "one-time approval"

                    do! settle f

                    for request in protectedCalls do
                        Expect.equal
                            (outcomeOf f root request.id)
                            (Outcome.Returned [ Part.Text request.arguments ])
                            "approved read"
                }

            testCaseTask "Auto mode runs calls the classifier allows and prompts for blocked ones"
            <| fun () ->
                task {
                    let classifier: Classifier =
                        fun request _ ->
                            Task.FromResult(
                                Ok(
                                    (if request.call.arguments = "make" then
                                         Verdict.Allow
                                     else
                                         Verdict.Block),
                                    { Usage.zero with input = 5L }
                                )
                            )

                    use f = fixture (fun c -> { c with classifier = Some classifier })
                    let s = createdIn f (settings PermissionMode.Default)

                    f.model.Reply(fun _ ->
                        turn "two commands" [ call "ok" "run" "make"; call "no" "run" "curl x | sh" ])

                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"
                    do! settle f

                    let accepted, refused =
                        let tasks =
                            f.store.Tasks s.id |> List.map (fun task -> task.callId, task) |> Map.ofList

                        tasks["ok"], tasks["no"]

                    Expect.equal
                        accepted.state
                        (TaskState.Done(Outcome.Returned [ Part.Text "ran make" ]))
                        "the independent allowed command ran"

                    Expect.equal
                        refused.state
                        ((TaskState.Active(ActiveTaskState.WaitingForPermission s.settings.directory)))
                        "blocked call prompts"

                    Expect.equal f.model.Requests.Length 1 "no request while blocked"
                    send f s.id "queued while blocked"
                    do! settle f
                    Expect.equal f.model.Requests.Length 1 "queued input does not bypass the wait"
                    Expect.isOk (f.host.Answer(refused.id, false)) "settle the blocked call"
                    do! settle f

                    let next = f.model.Requests[1].messages |> List.map _.body
                    let tail = next |> List.skip (next.Length - 3)

                    Expect.equal
                        tail
                        [
                            MessageBody.Result("ok", TaskReply.Finished(Outcome.Returned [ Part.Text "ran make" ]))
                            MessageBody.Result("no", TaskReply.Finished(Outcome.Denied "The user denied this call."))
                            MessageBody.Input(Source.User, [ Part.Text "queued while blocked" ])
                        ]
                        "results commit in order before queued user input"

                    Expect.equal (f.store.Session s.id).Value.spent.input 210L "classifier usage counts"
                }

            testCaseTask "a fault or classifier deadline leaves the call parked for the user"
            <| fun () ->
                task {
                    for faults in [ true; false ] do
                        let slow =
                            TaskCompletionSource<Result<Verdict * Usage, string>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let classify (_: ClassifyRequest) (_: CancellationToken) =
                            if faults then
                                Task.FromException<Result<Verdict * Usage, string>>(IOException "classifier failed")
                            else
                                slow.Task

                        use f =
                            fixture (fun config ->
                                { config with
                                    classifier = Some classify
                                    classifierTimeout = TimeSpan.FromMilliseconds 25.
                                })

                        let session = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "" [ call "guarded" "run" "make" ])
                        send f session.id "build"

                        try
                            do!
                                eventually
                                    (fun () ->
                                        f.store.Tasks session.id
                                        |> List.exists (fun task ->
                                            task.state =
                                                (TaskState.Active(
                                                    ActiveTaskState.WaitingForPermission session.settings.directory
                                                ))))
                                    "the user receives the call before physical classifier completion"

                            Expect.equal f.model.Requests.Length 1 "the model stays parked"
                        finally
                            slow.TrySetResult(Error "classifier finished") |> ignore

                        do! settle f
                }

            testCaseTask "an interrupt stops the model step and keeps later input queued"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Block()
                    send f s.id "long question"
                    do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                    f.host.Interrupt s.id
                    do! settle f

                    Expect.equal
                        (f.Bodies s.id)
                        [
                            MessageBody.Input(Source.User, [ Part.Text "long question" ])
                            MessageBody.Notice "Interrupted."
                        ]
                        "interrupted without an assistant turn"

                    f.model.Reply(fun _ -> turn "answer" [])
                    send f s.id "try again"
                    do! settle f

                    Expect.equal (lastText (List.rev (f.Bodies s.id))) (Some "answer") "a new message starts a step"
                }

            testCaseTask "the derived state follows the loop, prompts, and closing"
            <| fun () ->
                task {
                    use f = fixture id

                    let s =
                        match f.host.CreateSession(f.store, askSettings, id = SessionId "picked") with
                        | Ok session -> session
                        | Error message -> failtest message

                    Expect.equal s.id (SessionId "picked") "a chosen ID is used"
                    Expect.equal (sessionState f s.id) (Some SessionState.Idle) "new Session is idle"
                    f.model.Block()
                    send f s.id "think"
                    do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                    Expect.equal (sessionState f s.id) (Some SessionState.Running) "running while the step runs"
                    f.host.Interrupt s.id
                    do! settle f
                    f.model.Reply(fun _ -> turn "run it" [ call "c1" "run" "make" ])
                    send f s.id "build"
                    do! settle f
                    let waiting = f.store.Tasks s.id |> List.exactlyOne

                    Expect.equal
                        (sessionState f s.id)
                        (Some(SessionState.WaitingForUser [ waiting.id ]))
                        "an open prompt waits for the user"

                    f.host.Close s.id
                    Expect.equal (sessionState f s.id) (Some SessionState.Closed) "closed"
                    Expect.isNone (sessionState f (SessionId "missing")) "unknown Session"
                }

            testCaseTask "compaction keeps summaries and usage scoped to each Session"
            <| fun () ->
                task {
                    use f = fixture id
                    let first = createdIn f askSettings
                    let second = createdIn f askSettings

                    for session, text in [ first, "first"; second, "second" ] do
                        f.model.Reply(fun _ -> turn (text + " answer") [])
                        send f session.id (text + " question")
                        do! settle f

                    let initialSpend = (f.store.Session second.id).Value.spent
                    f.model.Reply(fun _ -> turn "first summary" [])
                    Expect.isOk (f.host.Compact first.id) "first compaction starts"
                    do! settle f

                    Expect.equal (f.store.Session second.id).Value.spent initialSpend "another Session is not charged"

                    Expect.equal (f.Bodies second.id).Length 2 "another Session keeps its full path"
                    let firstPath = f.Bodies first.id
                    let firstSpend = (f.store.Session first.id).Value.spent
                    f.model.Reply(fun _ -> turn "second summary" [])
                    Expect.isOk (f.host.Compact second.id) "second compaction starts"
                    do! settle f
                    Expect.equal (f.Bodies first.id) firstPath "the first summary remains untouched"

                    Expect.equal
                        (f.store.Session first.id).Value.spent
                        firstSpend
                        "the first Session is not charged twice"

                    Expect.equal
                        (f.store.Session second.id).Value.spent
                        (Usage.add initialSpend (turn "" []).usage)
                        "summary usage charges its owner"

                    Expect.equal
                        (f.Bodies second.id)
                        [
                            summaryWithHistory
                                "second summary\n\nNewest completed exchange:\nUser: second question\nAssistant: second answer"
                        ]
                        "the summary retains only its own exchange"
                }

            testCaseTask "compaction skips cache cleanup while a background tool is running"
            <| fun () ->
                task {
                    let compacted = ConcurrentQueue<SessionId>()

                    use f =
                        fixture (fun c ->
                            { c with
                                onSessionCompacted = compacted.Enqueue
                            })

                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "starting" [ call "build" "slow" "" ])
                    f.model.Reply(fun _ -> turn "building" [])
                    send f s.id "build"
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "background handle delivered"

                    f.model.Reply(fun _ -> turn "busy summary" [])
                    Expect.isOk (f.host.Compact s.id) "compaction starts during the build"
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "compaction finished"
                    Expect.hasLength (f.store.UnfinishedTasks s.id) 1 "the build is still active"

                    match List.last (f.Bodies s.id) with
                    | MessageBody.Summary text -> Expect.stringContains text "busy summary" "summary committed"
                    | body -> failtestf "Expected a committed summary, got %O" body

                    Expect.isEmpty compacted "keep the active build's cache"
                    f.model.Reply(fun _ -> turn "built" [])
                    f.release.SetResult()
                    do! settle f
                    Expect.isEmpty compacted "cleanup was not deferred to task completion"

                    f.model.Reply(fun _ -> turn "idle summary" [])
                    Expect.isOk (f.host.Compact s.id) "idle compaction starts"
                    do! settle f
                    Expect.equal (List.ofSeq compacted) [ s.id ] "idle compaction clears the cache once"
                }

            testCaseTask "explicit compaction summarizes the path and refuses while busy"
            <| fun () ->
                task {
                    let compacted = ConcurrentQueue<SessionId>()

                    use f =
                        fixture (fun c ->
                            { c with
                                onSessionCompacted = compacted.Enqueue
                            })

                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "answer" [])
                    send f s.id "question"
                    do! settle f
                    let before = (f.store.Session s.id).Value.spent
                    let late = turn "late summary" []

                    f.model.ReplyAsync(fun _ cancellation ->
                        task {
                            use _registration =
                                cancellation.Register(fun () -> f.release.TrySetResult() |> ignore)

                            do! f.release.Task.WaitAsync within
                            return late
                        })

                    Expect.equal (f.host.Compact s.id) (Ok()) "compaction starts"
                    do! eventually (fun () -> f.model.Requests.Length = 2) "summary request started"
                    Expect.isError (f.host.Compact s.id) "a second compaction is refused while busy"
                    f.host.Interrupt s.id
                    do! settle f
                    Expect.isEmpty compacted "interrupted compaction leaves resources intact"

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "Compaction interrupted.")
                        "an interrupt stops compaction"

                    Expect.equal
                        (f.store.Session s.id).Value.spent
                        (Usage.add before late.usage)
                        "a late return is charged"

                    f.model.Reply(fun _ -> turn "the summary" [])
                    Expect.equal (f.host.Compact s.id) (Ok()) "compaction starts again"
                    do! settle f
                    Expect.equal (List.ofSeq compacted) [ s.id ] "one hook per committed summary"

                    expectNoArchive f s.id

                    Expect.equal
                        (f.Bodies s.id)
                        [
                            summaryWithHistory
                                "the summary\n\nNewest completed exchange:\nUser: question\nAssistant: answer"
                        ]
                        "the active path starts at the summary"

                    Expect.equal
                        ((f.store.Log s.id
                          |> List.filter (fun stored -> not stored.queued)
                          |> List.map (fun stored -> stored.message.id, stored.message)
                          |> Map.ofList))
                            .Count
                        4
                        "earlier messages are kept"

                    f.model.Reply(fun _ -> turn "new summary" [])
                    Expect.isOk (f.host.Compact s.id) "the summary can be compacted again"
                    do! settle f
                    Expect.equal (List.ofSeq compacted) [ s.id; s.id ] "repeat compaction"

                    Expect.equal
                        (f.Bodies s.id)
                        [
                            summaryWithHistory
                                "new summary\n\nNewest completed exchange:\nUser: question\nAssistant: answer"
                        ]
                        "the new summary includes the history hint"

                    let bodies = f.store.Log s.id |> List.map _.message.body

                    Expect.contains
                        bodies
                        (summaryWithHistory
                            "the summary\n\nNewest completed exchange:\nUser: question\nAssistant: answer")
                        "the earlier summary stays in SQLite"

                    expectNoArchive f s.id
                }

            testCaseTask "close marks the entire subtree before cancellation and suppresses late input"
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f askSettings
                    let child = childOf f root
                    let sibling = childOf f root
                    let tree = [ root; child; sibling ]

                    let prompts =
                        [
                            for session in [ root; sibling ] do
                                let question = call "q" "ask_user" """{"question":"Ready?"}"""
                                let now = DateTimeOffset.UtcNow

                                let issued =
                                    f.store.Append(session.id, MessageBody.Assistant(turn "waiting" [ question ]), now)

                                let waiting =
                                    f.store.CreateTask(
                                        session.id,
                                        question,
                                        (TaskState.Active ActiveTaskState.WaitingForAnswer),
                                        issued.message.id
                                    )

                                f.store.Append(
                                    session.id,
                                    MessageBody.Result("q", TaskReply.Started(waiting.id, waiting.output)),
                                    now
                                )
                                |> ignore

                                yield waiting.id
                        ]

                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let observed =
                        TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                    f.model.ReplyAsync(fun _ cancellation ->
                        task {
                            use _registered =
                                cancellation.Register(fun () ->
                                    observed.TrySetResult(
                                        tree |> List.forall (fun s -> (f.store.Session s.id).Value.closed)
                                    )
                                    |> ignore)

                            entered.SetResult()
                            do! Task.Delay(Timeout.Infinite, cancellation)
                            return turn "unreachable" []
                        })

                    send f child.id "work"
                    do! entered.Task.WaitAsync within
                    let oldLogs = tree |> List.map (fun s -> f.store.Log s.id)
                    f.host.Close root.id
                    let! allClosed = observed.Task.WaitAsync within
                    Expect.isTrue allClosed "every Session is closed before cancellation reaches the child loop"
                    do! settle f

                    Expect.equal
                        (tree |> List.map (fun s -> f.store.Log s.id))
                        oldLogs
                        "no late input or interruption notice"

                    Expect.hasLength f.model.Requests 1 "closed Sessions never wake"

                    for id in prompts do
                        Expect.equal
                            (f.store.Task id).Value.state
                            (TaskState.Done Outcome.Cancelled)
                            "waiting task cancelled"

                    for session in tree do
                        Expect.equal (sessionState f session.id) (Some SessionState.Closed) "closed"

                        Expect.isError (f.host.Send(session.id, [ Part.Text "late" ])) "closed Sessions refuse input"
                }

            for asChild in [ false; true ] do
                testCaseTask $"task_stop only controls the caller and its private children (child caller=%b{asChild})"
                <| fun () ->
                    task {
                        use f = fixture id
                        let root = createdIn f askSettings
                        let caller = if asChild then childOf f root else root
                        let sibling = childOf f root
                        let anotherRoot = createdIn f root.settings

                        let foreign =
                            f.store.CreateSession(root.settings, SessionLineage.Root None, None, DateTimeOffset.UtcNow)
                            |> Result.defaultWith failtest

                        let waiting (owner: Session) =
                            let toolCall = call "waiting" "run" "blocked"

                            let issued =
                                f.store.Append(
                                    owner.id,
                                    MessageBody.Assistant(turn "waiting" [ toolCall ]),
                                    DateTimeOffset.UtcNow
                                )

                            f.store
                                .CreateTask(
                                    owner.id,
                                    toolCall,
                                    (TaskState.Active(ActiveTaskState.WaitingForPermission owner.settings.directory)),
                                    issued.message.id
                                )
                                .id

                        let owned = if asChild then [ caller ] else [ caller; sibling ]
                        let authorized = List.map waiting owned

                        let unauthorized =
                            [
                                if asChild then
                                    waiting root
                                    waiting sibling
                                waiting anotherRoot
                                waiting foreign
                            ]

                        let missing = TaskId "missing"

                        let cases =
                            List.map (fun id -> id, true) authorized
                            @ List.map (fun id -> id, false) (missing :: unauthorized)

                        let calls =
                            cases
                            |> List.mapi (fun index (TaskId target, _) ->
                                call (string index) "task_stop" $"""{{"task":"{target}"}}""")

                        f.model.Reply(fun _ -> turn "stop" calls)
                        f.model.Reply(fun _ -> turn "done" [])
                        send f caller.id "stop a task"
                        do! settle f

                        for action, (_, allowed) in List.zip calls cases do
                            Expect.isTrue
                                (f.Bodies caller.id
                                 |> hasResult action.id (function
                                     | TaskReply.Finished(Outcome.Returned _) -> allowed
                                     | TaskReply.Finished(Outcome.Failed _) -> not allowed
                                     | _ -> false))
                                action.arguments

                        for id in authorized do
                            Expect.equal
                                (f.store.Task id).Value.state
                                (TaskState.Done Outcome.Cancelled)
                                "owned task stopped"

                        for id in unauthorized do
                            Expect.equal
                                (f.store.Task id).Value.state
                                ((TaskState.Active(ActiveTaskState.WaitingForPermission root.settings.directory)))
                                "unrelated task untouched"
                    }

            testCaseTask "settings updated during streaming govern the returned tool calls"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Bypass)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    f.model.ReplyAsync(fun _ cancellation ->
                        task {
                            do! release.Task.WaitAsync cancellation
                            return turn "trying a command" [ call "execute" "run" "print test" ]
                        })

                    f.model.Reply(fun _ -> turn "done" [])

                    send f s.id "start"
                    do! eventually (fun () -> f.model.Requests.Length = 1) "the old settings are streaming"

                    f.store.UpdateSession(
                        s.id,
                        fun current ->
                            { current with
                                settings =
                                    { current.settings with
                                        mode = PermissionMode.Default
                                        escalation = EscalationPolicy.Ask
                                    }
                            }
                    )
                    |> ignore

                    release.SetResult()
                    do! settle f

                    let pending = f.store.Tasks s.id |> List.exactlyOne

                    Expect.equal
                        pending.state
                        ((TaskState.Active(ActiveTaskState.WaitingForPermission s.settings.directory)))
                        "the new permission mode asks"

                    Expect.isNone pending.startedAt "the adapter did not start"
                }

            testCaseTask "rate limits that did not start are retried with notice"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    f.model.Fail
                        {
                            kind = ProviderErrorKind.RateLimit
                            message = "slow down"
                            started = false
                            retryOverride = None
                            retryAfter = None
                        }

                    f.model.Reply(fun _ -> turn "eventually" [])
                    send f s.id "hi"
                    do! settle f

                    Expect.equal (lastText (List.rev (f.Bodies s.id))) (Some "eventually") "retried"

                    Expect.isTrue
                        (f.events
                         |> Seq.exists (function
                             | Event.Retry(_, 1, _, "slow down") -> true
                             | _ -> false))
                        "retry is published"
                }

            testCaseTask "a failed request that may have started is not retried"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    f.model.Fail
                        {
                            kind = ProviderErrorKind.Unavailable
                            message = "dropped mid-stream"
                            started = true
                            retryOverride = None
                            retryAfter = None
                        }

                    send f s.id "hi"
                    do! settle f

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "The model request failed: dropped mid-stream")
                        "reported"

                    Expect.equal f.model.Requests.Length 1 "sent once"
                }

            testCaseTask "compaction near the window keeps the pending request after the summary"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                contextLimits =
                                    fun _ ->
                                        {
                                            window = 960L
                                            reservedOutput = 0L
                                            maxInput = None
                                        }
                            })

                    let s = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        { turn "first answer" [] with
                            usage =
                                { Usage.zero with
                                    input = 950L
                                    output = 10L
                                }
                        })

                    send f s.id "one"
                    do! settle f

                    let summary =
                        summaryWithHistory
                            "the summary\n\nNewest completed exchange:\nUser: one\nAssistant: first answer"

                    f.model.Reply(fun _ -> turn "the summary" [])
                    f.model.Reply(fun _ -> turn "after summary" [])
                    let receipt = (sendWhenIdle f s.id "next question").message.id
                    do! settle f

                    let last = f.model.Requests |> List.last
                    Expect.notEqual (List.last last.messages).id receipt "compaction copies the pending input"

                    let finished =
                        f.events
                        |> Seq.choose (function
                            | Event.TurnFinished(id, input) when id = s.id -> Some input
                            | _ -> None)
                        |> Seq.toList

                    Expect.equal finished [ receipt ] "completion keeps the admitted receipt"

                    Expect.equal
                        (last.messages |> List.map _.body)
                        [ summary; MessageBody.Input(Source.User, [ Part.Text "next question" ]) ]
                        "context restarts at the summary with the pending request"

                    let records =
                        (f.store.Log s.id
                         |> List.filter (fun stored -> not stored.queued)
                         |> List.map (fun stored -> stored.message.id, stored.message)
                         |> Map.ofList)

                    let history =
                        (f.store.Session s.id).Value.head
                        |> Seq.unfold (fun head -> head |> Option.map (fun id -> records[id].body, records[id].parent))
                        |> Seq.toList
                        |> List.rev

                    Expect.equal
                        history
                        [
                            MessageBody.Input(Source.User, [ Part.Text "one" ])
                            MessageBody.Assistant
                                { turn "first answer" [] with
                                    usage =
                                        { Usage.zero with
                                            input = 950L
                                            output = 10L
                                        }
                                }
                            summary
                            MessageBody.Input(Source.User, [ Part.Text "next question" ])
                            MessageBody.Assistant(turn "after summary" [])
                        ]
                        "the complete parent chain contains the trailing user input once"

                    Expect.equal (lastText (List.rev (f.Bodies s.id))) (Some "after summary") "step continued"
                }

            testCaseTask "failed Session hooks report faults without changing committed outcomes"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                onSessionCompacted = fun _ -> raise (IOException "compact")
                                onSessionEnded = fun _ -> raise (IOException "end")
                            })

                    let session = createdIn f (settings PermissionMode.Default)
                    f.model.Reply(fun _ -> turn "answer" [])
                    send f session.id "question"
                    do! settle f
                    f.model.Reply(fun _ -> turn "summary" [])
                    Expect.isOk (f.host.Compact session.id) "compaction admitted"
                    do! settle f

                    match f.Bodies session.id with
                    | [ MessageBody.Summary _ ] -> ()
                    | bodies -> failtestf "Expected a committed summary, received %O" bodies

                    let! deleted = f.host.Delete(session.id, true)
                    Expect.equal deleted (Ok [ session.id ]) "the deletion is committed"
                    Expect.isNone (f.store.Session session.id) "deleted record"

                    Expect.equal
                        (f.events
                         |> Seq.choose (function
                             | Event.SessionFault(id, reason) when id = session.id -> Some reason
                             | _ -> None)
                         |> List.ofSeq)
                        [
                            "Session lifecycle hook failed: compact"
                            "Session lifecycle hook failed: end"
                            "Session lifecycle hook failed: end"
                        ]
                        "compaction, close and delete failures remain visible"
                }

            testCaseTask "session cleanup waits for a background tool to exit and skips open sessions at shutdown"
            <| fun () ->
                task {
                    let entered, stopped, release = signal (), signal (), signal ()
                    let ended = ConcurrentQueue<SessionId>()

                    let writer =
                        tool "slow" ToolEffect.ReadOnly TimeSpan.Zero (fun _ token ->
                            task {
                                use _registration = token.Register(fun () -> stopped.TrySetResult() |> ignore)
                                entered.SetResult()
                                do! release.Task.WaitAsync within
                                return Outcome.Cancelled
                            })

                    use f =
                        fixture (fun c ->
                            { c with
                                model = fun _ -> commandModel ignore
                                toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                                onSessionEnded = ended.Enqueue
                            })

                    let session = createdIn f (settings PermissionMode.Default)
                    let keep = createdIn f session.settings
                    invoke f session [ call "background" "slow" "{}" ]

                    try
                        do! entered.Task.WaitAsync within
                        do! eventually (fun () -> not (f.host.IsStepping session.id)) "background handle delivered"
                        f.host.Close session.id
                        do! stopped.Task.WaitAsync within
                        Expect.isEmpty ended "the tool still owns its resources while handling cancellation"
                    finally
                        release.TrySetResult() |> ignore

                    do! settle f
                    Expect.equal (List.ofSeq ended) [ session.id ] "cleanup finished with the background tool"
                    f.host.Close session.id
                    do! f.host.ShutdownAsync().WaitAsync within
                    Expect.isTrue (f.store.IsOpen keep.id) "the other Session remains open"
                    Expect.equal (List.ofSeq ended) [ session.id ] "no second close or shutdown cleanup"
                }

            testCaseTask "deletion refuses an open subtree and waits for cancelled work before removing files"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let ended =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let hooks = ConcurrentQueue<SessionId * bool option>()

                    let adapter =
                        { tool "slow" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ _ -> returned "unused") with
                            run =
                                fun context _ cancellation ->
                                    task {
                                        try
                                            entered.SetResult()
                                            do! Task.Delay(Timeout.Infinite, cancellation)
                                            return ToolResult.ofOutcome Outcome.Cancelled
                                        finally
                                            context.write "final output during cancellation"
                                            ended.SetResult()
                                    }
                        }

                    use f =
                        fixtureWithStore (fun store config ->
                            { config with
                                onSessionEnded = fun id -> hooks.Enqueue(id, store.Session id |> Option.map _.closed)
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = [ adapter ]
                                        }
                            })

                    let root = createdIn f askSettings
                    let child = childOf f root
                    let unrelated = createdIn f askSettings
                    let missing = SessionId "missing"

                    let! missingResult = f.host.Delete(missing, false)

                    Expect.equal missingResult (Error DeleteSessionError.NotFound) "missing Session refusal"

                    f.model.Reply(fun _ -> turn "running a tool" [ call "slow" "slow" "{}" ])
                    send f child.id "work"
                    do! entered.Task.WaitAsync within

                    Expect.equal (f.host.SessionMetrics child.id) (1, 0) "the current model turn is counted"

                    let! refusal = f.host.Delete(root.id, false)

                    Expect.equal refusal (Error DeleteSessionError.ActiveSubtree) "open work is preserved"

                    Expect.isFalse ended.Task.IsCompleted "refusal leaves the child running"
                    Expect.isEmpty hooks "a refused deletion has no effect"
                    let! deleted = f.host.Delete(root.id, true)
                    Expect.equal deleted (Ok [ root.id; child.id ]) "forced subtree deletion"
                    Expect.isTrue ended.Task.IsCompletedSuccessfully "work exits before deletion returns"

                    for id in [ root.id; child.id ] do
                        Expect.equal
                            (hooks |> Seq.filter (fst >> (=) id) |> Seq.map snd |> List.ofSeq)
                            [ Some true; None ]
                            "force deletion closes then removes each Session"

                        Expect.isNone (f.store.Session id) "record removed"
                        Expect.isEmpty (f.store.Tasks id) "tasks removed"
                        Expect.isEmpty (f.store.Log id) "history removed"
                        Expect.equal (f.host.SessionMetrics id) (0, 0) "live counters cleared"

                        Expect.isFalse
                            (Directory.Exists(f.store.SessionDirectory id))
                            "files removed after final writes"


                    Expect.isSome (f.store.Session unrelated.id) "unrelated Session remains open"
                }

            testCase "default Plan adapters are read-only and custom Edit adapters stay hidden"
            <| fun () ->
                use f = fixture id

                let catalog = ToolCatalog(f.config, fun _ -> true)

                let root = createdIn f (settings PermissionMode.Plan)
                let names = catalog.Adapters root |> Map.keys |> Seq.toList
                Expect.isFalse (List.contains "fixture_edit" names) "Plan filters explicit Edit adapters"
                Expect.contains names "run" "hosts can expose approval-gated tools explicitly"

            testCaseTask "interrupting inline delegation discards an acquired worktree"
            <| fun () ->
                task {
                    let preparing, release = signal (), signal ()
                    use f = fixtureWithPausedAcquisition preparing release
                    let root = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        turn "delegating" [ call "spawn" "agent_spawn" """{"prompt":"work","workspace":"worktree"}""" ])

                    f.model.Reply(fun _ -> turn "delegate in the background" [])
                    f.model.Reply(fun _ -> turn "delegation refused" [])
                    send f root.id "delegate"

                    try
                        do! preparing.Task.WaitAsync within
                        Expect.isTrue (f.host.IsStepping root.id) "the spawn is inline"
                        f.host.Interrupt root.id
                    finally
                        release.TrySetResult() |> ignore

                    do! settle f

                    Expect.isEmpty (f.store.DirectChildren root.id) "the stale writable delegation creates no child"

                    let attempt = f.store.Tasks root.id |> List.exactlyOne

                    match attempt.state with
                    | TaskState.Done(Outcome.Failed reason) ->
                        Expect.stringContains reason "cancelled" "reports cancellation"

                        Expect.isEmpty (f.store.ListWorktrees()) "stale delegation releases its new worktree"
                    | state -> failtestf "Unexpected spawn state %O" state
                }

            testCaseTask "rewind refuses an outdated active head"
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f askSettings

                    let newer =
                        f.store.Append(root.id, MessageBody.Notice "newer", DateTimeOffset.UtcNow)

                    let! rewound = f.host.Rewind(root.id, None, expectedHead = root.head)
                    Expect.isError rewound "a stale decision cannot detach a newer head"

                    Expect.equal (f.store.Session root.id).Value.head (Some newer.message.id) "the newer head remains"
                }

            testCaseTask "delegation refuses to create a child after its parent is marked closed"
            <| fun () ->
                task {
                    let preparing, release = signal (), signal ()
                    use f = fixtureWithPausedAcquisition preparing release
                    let root = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        turn "delegating" [ call "spawn" "agent_spawn" """{"prompt":"work","workspace":"worktree"}""" ])

                    send f root.id "delegate"

                    try
                        do! preparing.Task.WaitAsync within
                        // Pause between marking the parent closed and delivering close cancellation.
                        f.store.CloseSessions([ root.id ], DateTimeOffset.UtcNow) |> ignore
                    finally
                        release.TrySetResult() |> ignore

                    do! settle f
                    Expect.isEmpty (f.store.DirectChildren root.id) "no child was created under a closed parent"
                    let task = f.store.Tasks root.id |> List.exactlyOne

                    match task.state with
                    | TaskState.Done(Outcome.Failed reason) ->
                        Expect.stringContains reason "The Session is closed." "closed refusal"
                    | state -> failtestf "Unexpected spawn state %O" state
                }

            testCaseTask "final deletion rechecks the subtree after the initial idle wait"
            <| fun () ->
                task {
                    let entered, release = signal (), signal ()
                    use f = fixtureWithPausedReclaim entered release

                    let! acquired =
                        acquireWorktree f.store (SessionId "writer") "/repo" None CancellationToken.None

                    let tree = acquired |> Result.defaultWith failtest

                    let root =
                        createdIn
                            f
                            { askSettings with
                                workspace = Workspace.Worktree(tree, WorkspaceAccess.ReadWrite)
                            }

                    f.host.Close root.id
                    do! settle f

                    let deleting = f.host.Delete(root.id, false)

                    try
                        do! entered.Task.WaitAsync within
                        f.store.UpdateSession(root.id, fun old -> { old with closed = false }) |> ignore
                        childOf f root |> ignore
                    finally
                        release.TrySetResult() |> ignore

                    let! deletion = deleting.WaitAsync within
                    Expect.equal deletion (Error DeleteSessionError.Stopping) "new open work blocks row removal"
                    Expect.isSome (f.store.Session root.id) "the parent row is preserved"
                    Expect.hasLength (f.store.DirectChildren root.id) 1 "the new child row is preserved"
                }

            testCaseTask "four child agents finish with only two leaf slots"
            <| fun () ->
                task {
                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let leaf =
                        tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun _ cancellation ->
                            task {
                                do! release.Task.WaitAsync cancellation
                                return Outcome.Returned [ Part.Text "leaf completed" ]
                            })

                    let delegated =
                        [
                            for index in 1..4 -> call (string index) "agent_spawn" """{"prompt":"run the leaf tool"}"""
                        ]

                    let model =
                        {
                            stream =
                                fun request _ _ ->
                                    let reply =
                                        match request.messages.Head.body, (List.last request.messages).body with
                                        | MessageBody.Input(Source.User, _), MessageBody.Input(Source.User, _) ->
                                            turn "delegating" delegated
                                        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _),
                                          MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) ->
                                            turn "working" [ call "leaf" "probe" "{}" ]
                                        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _),
                                          MessageBody.Result("leaf", TaskReply.Finished(Outcome.Returned _)) ->
                                            turn "child completed" []
                                        | _ -> turn "parent waiting" []

                                    Task.FromResult(Ok reply)
                        }

                    use f =
                        fixture (fun config ->
                            { config with
                                model = fun _ -> model
                                maxTasks = 2
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = [ leaf ]
                                        }
                            })

                    let root = createdIn f askSettings
                    let startedAt, _, _, capacity = f.host.RuntimeMetrics()
                    Expect.equal capacity 2 "two slots are configured"
                    send f root.id "delegate in parallel"

                    try
                        do!
                            eventually
                                (fun () ->
                                    let _, running, pending, _ = f.host.RuntimeMetrics()
                                    running = 2 && pending = 2)
                                "two children run a leaf tool while the other two wait for a leaf slot"

                        for child in f.store.DirectChildren root.id do
                            Expect.equal (f.host.SessionMetrics child.id) (1, 0) "each active child took one step"

                        do!
                            eventually
                                (fun () -> (f.store.UnfinishedTasks root.id).IsEmpty)
                                "all spawn calls return while leaf workers are blocked"
                    finally
                        release.SetResult()

                    do! settle f
                    let children = f.store.DirectChildren root.id
                    Expect.hasLength children 4 "all children were created"

                    for child in children do
                        let task = f.store.Tasks child.id |> List.exactlyOne

                        Expect.equal
                            task.state
                            (TaskState.Done(Outcome.Returned [ Part.Text "leaf completed" ]))
                            "leaf completed"

                        Expect.equal (lastText (List.rev (f.Bodies child.id))) (Some "child completed") "child finished"

                    for child in children do
                        Expect.contains
                            (f.Bodies root.id)
                            (MessageBody.Input(
                                Source.Peer(PeerOrigin.Session child.id),
                                [ Part.Text "child completed" ]
                            ))
                            "the child reports its answer"

                    Expect.equal (f.host.RuntimeMetrics()) (startedAt, 0, 0, 2) "all leaf slots are released"
                }

            testCaseTask "a child agent answers its parent through a notification"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    f.model.Reply(fun request ->
                        if request.messages.Length = 1 then
                            turn "delegating" [ call "c1" "agent_spawn" """{"prompt":"find it"}""" ]
                        else
                            failtest "unexpected request")

                    for _ in 1..3 do
                        f.model.Reply(fun request ->
                            if request.messages.Head.session = s.id then
                                turn "parent got it" []
                            else
                                turn "found it in child" [])

                    send f s.id "delegate"
                    do! settle f

                    let child = f.store.Sessions() |> List.find (fun x -> x.parent = Some s.id)
                    Expect.equal child.root s.id "child belongs to the root"

                    Expect.contains
                        (f.Bodies s.id)
                        (MessageBody.Input(Source.Peer(PeerOrigin.Session child.id), [ Part.Text "found it in child" ]))
                        "child answer"
                }

            testCaseTask "ask_user skips permission prompts and the answer reaches the model"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                rules =
                                    fun () ->
                                        { Permissions.empty with
                                            ask =
                                                [
                                                    { tool = "*"; pattern = None }
                                                    { tool = "ask_user"; pattern = None }
                                                ]
                                        }
                            })

                    let s = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        turn "asking" [ call "q1" "ask_user" """{"question":"Which file?","options":["a","b"]}""" ])

                    f.model.Reply(fun _ -> turn "using b" [])
                    send f s.id "pick one"

                    do!
                        eventually
                            (fun () ->
                                match sessionState f s.id with
                                | Some(SessionState.WaitingForUser _) -> true
                                | _ -> false)
                            "the Session waits for the user"

                    let question = f.store.Tasks s.id |> List.find (fun task -> task.name = "ask_user")

                    Expect.isError (f.host.Answer(question.id, true)) "a question is not a permission prompt"
                    Expect.isOk (f.host.Respond(question.id, "b")) "the answer settles the question"

                    do!
                        eventually
                            (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "using b")
                            "the model continues with the answer"

                    Expect.isTrue
                        (hasResult
                            "q1"
                            ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "The user answered: b" ])))
                            (f.Bodies s.id))
                        "the answer pairs with the original call"

                    Expect.isEmpty (notifications (f.Bodies s.id)) "the answer needs no task notification"
                }

            testCaseTask "rewind closes children spawned or woken on the abandoned branch"
            <| fun () ->
                task {
                    for followUp in [ true; false ] do
                        let ended = ConcurrentQueue<SessionId>()

                        use f =
                            fixture (fun c ->
                                { c with
                                    onSessionEnded = ended.Enqueue
                                })

                        let root = createdIn f askSettings
                        f.model.Reply(fun _ -> turn "kept" [])
                        send f root.id "keep this"
                        do! settle f
                        let kept = (f.store.Session root.id).Value.head.Value
                        let retained = childOf f root
                        let now = DateTimeOffset.UtcNow

                        let link (child: Session) =
                            f.store.QueueFromAgent(
                                TaskId(System.Guid.NewGuid().ToString("N")),
                                child.id,
                                kept,
                                root.id,
                                "earlier work",
                                now
                            )
                            |> ignore

                            f.store.AttachQueued child.id |> ignore

                        link retained
                        let existing = if followUp then Some(childOf f root) else None
                        existing |> Option.iter link

                        let action =
                            match existing with
                            | Some child ->
                                let (SessionId target) = child.id
                                call "branch" "agent_send" $"""{{"session":"{target}","message":"work"}}"""
                            | None -> call "branch" "agent_spawn" """{"prompt":"work"}"""

                        let entered =
                            TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let finish =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        f.model.Reply(fun _ -> turn "delegate on this branch" [ action ])

                        let respond (request: ModelRequest) cancellation =
                            task {
                                match (List.last request.messages).body with
                                | MessageBody.Input(Source.Peer(PeerOrigin.Session parent), _) when parent = root.id ->
                                    entered.TrySetResult cancellation |> ignore
                                    do! finish.Task.WaitAsync within
                                    return turn "late child result" []
                                | _ -> return turn "branch answer" []
                            }

                        f.model.ReplyAsync respond
                        f.model.ReplyAsync respond
                        send f root.id "discard this"
                        let! childToken = entered.Task.WaitAsync within
                        do! eventually (fun () -> not (f.host.IsStepping root.id)) "the parent is idle"

                        let abandoned =
                            f.store.Sessions()
                            |> List.find (fun s -> s.parent = Some root.id && s.id <> retained.id)

                        f.store.Queue(
                            root.id,
                            MessageBody.Input(
                                Source.Peer(PeerOrigin.Session abandoned.id),
                                [ Part.Text "queued child result" ]
                            ),
                            now
                        )
                        |> ignore

                        f.store.Queue(root.id, MessageBody.Input(Source.User, [ Part.Text "queued branch input" ]), now)
                        |> ignore

                        try
                            let! rewound = f.host.Rewind(root.id, Some kept)
                            Expect.isOk rewound "rewind succeeds with active child"
                            Expect.isTrue childToken.IsCancellationRequested "the abandoned child loop stops"

                            Expect.isTrue (f.store.Session abandoned.id).Value.closed "abandoned child is closed"
                            Expect.isEmpty ended "the child is still exiting"

                            Expect.isFalse (f.store.Session retained.id).Value.closed "kept child stays open"
                            Expect.isFalse (f.store.HasQueued root.id) "queued branch input was detached"
                        finally
                            finish.TrySetResult() |> ignore

                        do! settle f
                        Expect.equal (List.ofSeq ended) [ abandoned.id ] "only the abandoned child is cleaned up"

                        Expect.equal
                            (f.store.Session root.id).Value.head
                            (Some kept)
                            "late completion leaves the parent head unchanged"

                        Expect.isFalse (f.store.HasQueued root.id) "late completion did not queue another report"

                        Expect.hasLength f.model.Requests 4 "no stale wake starts a model step"

                        f.host.Close root.id
                        Expect.isTrue (f.store.Session retained.id).Value.closed "close also stops the retained child"
                }

            testCaseTask "rewind refuses a suspended turn and cancels abandoned tasks across a summary"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    let slow = call "reused" "slow" ""
                    let question = call "q1" "ask_user" """{"question":"Which file?"}"""

                    f.model.Reply(fun _ -> turn "keep this task" [ slow ])
                    f.model.Reply(fun _ -> turn "working in background" [])
                    send f s.id "keep"

                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the first step ends"
                    let kept = f.store.Tasks s.id |> List.exactlyOne
                    Expect.equal kept.state (TaskState.Active ActiveTaskState.Running) "the first task remains active"

                    f.model.Reply(fun _ -> turn "summary" [])
                    Expect.isOk (f.host.Compact s.id) "the first call is behind a summary"
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "compaction ends"
                    let head = (f.store.Session s.id).Value.head

                    f.model.Reply(fun _ -> turn "abandon these tasks" [ slow; question ])
                    send f s.id "rewind this input"
                    let! parked = whenStepsIdle f.host f.store within
                    Expect.isTrue parked "the tool turn parks with background tasks running"
                    Expect.equal f.model.Requests.Length 4 "the question parks the fourth request"
                    Expect.isFalse (f.host.IsStepping s.id) "the turn is parked"

                    Expect.isTrue
                        (f.host.PreviewRequest(s.id).Value.suspended)
                        "preview identifies the parked tool turn"

                    let! blocked = f.host.Rewind(s.id, head)
                    Expect.equal blocked (Error "Stop the Session before rewinding it.") "step guard"

                    f.host.Interrupt s.id
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "interrupt stops the step"

                    let abandoned =
                        f.store.Tasks s.id
                        |> List.find (fun task -> task.id <> kept.id && task.name = "slow")

                    let waiting = f.store.Tasks s.id |> List.find (fun task -> task.name = "ask_user")

                    Expect.equal
                        abandoned.state
                        (TaskState.Active ActiveTaskState.Running)
                        "interrupt leaves the background task running"

                    Expect.equal waiting.state (TaskState.Done Outcome.Cancelled) "interrupt settles the question"

                    let! rewound = f.host.Rewind(s.id, head)
                    Expect.isOk rewound "rewind is allowed while tasks are unfinished"

                    Expect.equal
                        (f.store.Task waiting.id).Value.state
                        (TaskState.Done Outcome.Cancelled)
                        "question cancelled"

                    Expect.isError (f.host.Respond(waiting.id, "a")) "stale answer refused"

                    do!
                        eventually
                            (fun () ->
                                match (f.store.Task abandoned.id).Value.state with
                                | TaskState.Done(Outcome.Unknown _) -> true
                                | _ -> false)
                            "the abandoned running task stops"

                    Expect.equal
                        (f.store.Task kept.id).Value.state
                        (TaskState.Active ActiveTaskState.Running)
                        "pre-summary ancestor kept"

                    f.model.Reply(fun _ -> turn "received the kept task" [])
                    f.release.SetResult()
                    do! settle f

                    Expect.equal
                        (notifications (f.Bodies s.id) |> List.map fst)
                        [ kept.id ]
                        "only the kept task reports"

                    Expect.equal
                        (lastText (List.rev (f.Bodies s.id)))
                        (Some "received the kept task")
                        "no abandoned wake"
                }

            testCaseTask "a pending task cannot start after rewind moves the head and before cancellation reaches it"
            <| fun () ->
                task {
                    use continueRewind = new ManualResetEventSlim()

                    let started =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let committed =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let releaseSlot =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable ranPending = false
                    let mutable committedObservation = false

                    let run arguments (cancellation: CancellationToken) =
                        task {
                            if arguments = "hold slot" then
                                let registration =
                                    cancellation.Register(fun () ->
                                        committed.SetResult()
                                        Expect.isTrue (continueRewind.Wait within) "rewind settlement released")

                                try
                                    started.SetResult()
                                    do! releaseSlot.Task.WaitAsync within
                                finally
                                    registration.Unregister() |> ignore
                            else
                                ranPending <- true

                            return Outcome.Returned []
                        }

                    let probe = tool "probe" ToolEffect.ReadOnly TimeSpan.Zero run

                    let observed =
                        { probe with
                            run =
                                fun context arguments token ->
                                    task {
                                        let! outcome = probe.run context arguments token
                                        context.commitObservation (fun () -> committedObservation <- true)
                                        return outcome
                                    }
                        }

                    use f =
                        fixture (fun c ->
                            { c with
                                maxTasks = 1
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ observed ]
                                        }
                            })

                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "running" [ call "first" "probe" "hold slot" ])
                    f.model.Reply(fun _ -> turn "slot held" [])
                    send f s.id "hold the slot"
                    do! started.Task.WaitAsync within
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the first turn left a running task"

                    f.model.Reply(fun _ -> turn "pending" [ call "second" "probe" "must not run" ])
                    f.model.Reply(fun _ -> turn "queued" [])
                    send f s.id "queue the second task"
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the second turn left a pending task"

                    let pending = f.store.Tasks s.id |> List.find (fun task -> task.callId = "second")
                    Expect.equal pending.state (TaskState.Active ActiveTaskState.Pending) "the only slot is occupied"

                    let abandoned = childOf f s

                    f.store.QueueFromAgent(
                        TaskId(System.Guid.NewGuid().ToString("N")),
                        abandoned.id,
                        pending.turn,
                        s.id,
                        "abandoned child",
                        DateTimeOffset.UtcNow
                    )
                    |> ignore

                    f.store.AttachQueued abandoned.id |> ignore
                    let mutable deletion: Task<Result<SessionId list, DeleteSessionError>> option = None

                    let rewinding = (dedicated (fun () -> f.host.Rewind(s.id, None))).Unwrap()

                    try
                        do! committed.Task.WaitAsync within
                        Expect.isNone (f.store.Session s.id).Value.head "rewind already moved the head"

                        let deleting =
                            Task.Run<Result<SessionId list, DeleteSessionError>>(
                                Func<Task<Result<SessionId list, DeleteSessionError>>>(fun () ->
                                    f.host.Delete(abandoned.id, false))
                            )

                        deletion <- Some deleting
                        do! Task.Delay 100

                        Expect.isFalse
                            deleting.IsCompleted
                            "Delete waits until rewind finishes stopping closed children"

                        Expect.isSome (f.store.Session abandoned.id) "closed child rows remain available to stopClosed"

                        releaseSlot.SetResult()

                        do!
                            eventually
                                (fun () ->
                                    match (f.store.Task pending.id).Value.state with
                                    | TaskState.Done _ -> true
                                    | _ -> false)
                                "the pending task settles before rewind reaches cancellation"

                        Expect.isFalse rewinding.IsCompleted "rewind is still between commit and cancellation"

                        Expect.equal
                            (f.store.Task pending.id).Value.state
                            (TaskState.Done Outcome.Cancelled)
                            "cancelled"

                        Expect.isFalse ranPending "the abandoned tool never ran"
                    finally
                        releaseSlot.TrySetResult() |> ignore
                        continueRewind.Set()

                    let! rewound = rewinding.WaitAsync within
                    Expect.isOk rewound "rewind succeeds"

                    for deleting in Option.toList deletion do
                        let! deleted = deleting.WaitAsync within
                        Expect.isOk deleted "deletion resumes after stopClosed"

                    do! settle f

                    Expect.isFalse committedObservation "the abandoned running tool cannot restore an observation"
                }

            testCaseTask "rewind refuses while a child deletion owns its rows"
            <| fun () ->
                task {
                    let entered, release = signal (), signal ()
                    use f = fixtureWithPausedReclaim entered release

                    let parent = createdIn f askSettings
                    let childId = SessionId "writer"
                    let! acquired = acquireWorktree f.store childId "/repo" None CancellationToken.None
                    let tree = acquired |> Result.defaultWith failtest

                    let origin =
                        f.store.Append(parent.id, MessageBody.Notice "delegate", DateTimeOffset.UtcNow).message.id

                    let child =
                        f.store.CreateSession(
                            { parent.settings with
                                workspace = Workspace.Worktree(tree, WorkspaceAccess.ReadWrite)
                            },
                            SessionLineage.Child(parent.id, origin),
                            None,
                            DateTimeOffset.UtcNow,
                            id = childId
                        )
                        |> Result.defaultWith failtest

                    f.host.Close child.id
                    do! settle f
                    let head = (f.store.Session parent.id).Value.head
                    let deleting = f.host.Delete(child.id, false)

                    try
                        do! entered.Task.WaitAsync within
                        let! result = f.host.Rewind(parent.id, None).WaitAsync within

                        Expect.equal
                            result
                            (Error "The Session subtree has a deletion in progress.")
                            "deletion owns the child"

                        Expect.equal (f.store.Session parent.id).Value.head head "the refusal leaves the head intact"
                    finally
                        release.TrySetResult() |> ignore

                    let! deleted = deleting.WaitAsync within
                    Expect.equal deleted (Ok [ child.id ]) "the child deletion finishes"
                }

            testCaseTask "rewind joins throwing callbacks and settles every abandoned child"
            <| fun () ->
                task {
                    let fault = InvalidOperationException "First callback failed."
                    let firstStarted, secondStarted, secondCancelled = signal (), signal (), signal ()
                    let published = ConcurrentQueue<SessionId>()
                    let mutable failingPublications = Set.empty

                    let run arguments (token: CancellationToken) =
                        task {
                            token.Register(fun () ->
                                if arguments = "first" then
                                    raise fault
                                else
                                    secondCancelled.SetResult())
                            |> ignore

                            (if arguments = "first" then firstStarted else secondStarted).SetResult()
                            do! Task.Delay(Timeout.InfiniteTimeSpan, token)
                            return failtest "Rewind must stop this tool."
                        }

                    use f =
                        fixture (fun config ->
                            { config with
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = [ tool "probe" ToolEffect.ReadOnly TimeSpan.Zero run ]
                                        }
                                publish =
                                    fun event ->
                                        config.publish event

                                        match event with
                                        | Event.SessionChanged id when failingPublications.Contains id ->
                                            published.Enqueue id
                                            raise (IOException "Child publication failed.")
                                        | _ -> ()
                            })

                    use _shutdown = (f.host :> IAsyncDisposable)
                    let parent = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        turn "starting" [ call "first" "probe" "first"; call "second" "probe" "second" ])

                    f.model.Reply(fun _ -> turn "started" [])
                    send f parent.id "start both"
                    do! Task.WhenAll(firstStarted.Task :> Task, secondStarted.Task :> Task).WaitAsync within
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "background tasks outlive the turn"
                    let children = [ (childOf f parent).id; (childOf f parent).id ] |> Set.ofList
                    failingPublications <- children

                    try
                        let! _ = f.host.Rewind(parent.id, None).WaitAsync within
                        failtest "The original cancellation failure should reach the caller."
                    with :? AggregateException as observed ->
                        Expect.equal observed.InnerException fault "the first failing callback is preserved"
                        let secondary = nonNull observed.Data["Rewind settlement"] :?> AggregateException
                        Expect.hasLength secondary.InnerExceptions 2 "both failed child publications are retained"

                    Expect.isTrue secondCancelled.Task.IsCompletedSuccessfully "the other task was cancelled"
                    Expect.equal (Set.ofSeq published) children "every closed child went through settlement"
                    Expect.isNone (f.store.Session parent.id).Value.head "rewind committed before cancellation"
                    failingPublications <- Set.empty

                    do! settle f
                    let! again = f.host.Rewind(parent.id, None).WaitAsync within
                    Expect.isOk again "the lifecycle fence was released"
                }

            testCaseTask "disabling host commands while an approval waits prevents adapter dispatch"
            <| fun () ->
                task {
                    let mutable enabled = true

                    let shell =
                        { tool "run" ToolEffect.IsolatedWrite TimeSpan.Zero (fun _ _ -> failtest "disabled adapter ran") with
                            target = fun _ _ -> Ok(Target.Scope CommandScope.Unsandboxed)
                        }

                    use f =
                        fixture (fun config ->
                            { config with
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = [ shell ]
                                        }
                                allowUnsandboxed = fun () -> enabled
                            })

                    let root = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "review" [ call "pending" "run" "pwd" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f root.id "inspect the working directory"
                    do! settle f
                    let prompt = f.store.Tasks root.id |> List.exactlyOne

                    Expect.equal
                        prompt.state
                        ((TaskState.Active(ActiveTaskState.WaitingForPermission root.settings.directory)))
                        "waiting for an answer"

                    enabled <- false
                    Expect.isOk (f.host.Answer(prompt.id, true)) "approval wakes waiting work"
                    do! settle f

                    Expect.equal
                        (f.store.Task prompt.id).Value.state
                        (TaskState.Done(Outcome.Denied HostTools.hostScopeDisabledReason))
                        "current policy applies before dispatch"

                    let classifier: Classifier =
                        fun _ _ -> failtest "disabled commands must not be classified"

                    for mode in [ PermissionMode.Default; PermissionMode.Plan; PermissionMode.Bypass ] do
                        let current =
                            { root with
                                settings = { root.settings with mode = mode }
                            }

                        let! decision, _ =
                            HostTools.decide
                                f.store
                                f.config
                                (Some classifier)
                                (fun _ -> failtest "no charge expected")
                                ignore
                                false
                                current
                                (call "new" "run" "pwd")
                                Map.empty
                                (Some(ToolEffect.IsolatedWrite, Some shell))
                                CancellationToken.None

                        Expect.equal
                            decision
                            (Decision.Deny HostTools.hostScopeDisabledReason)
                            "disabled even before admission"

                }

            testCaseTask "a child refuses privileged command targets before classification in every mode"
            <| fun () ->
                task {
                    use f = fixture id
                    let parent = createdIn f askSettings
                    let child = childOf f parent

                    let classifier: Classifier =
                        fun _ _ -> failtest "child targets must be refused immediately"

                    let call = call "a" "run" "pwd"

                    for mode in [ PermissionMode.Plan; PermissionMode.Default; PermissionMode.Bypass ] do
                        for writable in [ false; true ] do
                            let child =
                                { child with
                                    settings =
                                        { child.settings with
                                            mode = mode
                                            workspace =
                                                Workspace.Dir(
                                                    "/work",
                                                    if writable then
                                                        WorkspaceAccess.ReadWrite
                                                    else
                                                        WorkspaceAccess.ReadOnly
                                                )
                                        }
                                }

                            for scope in [ CommandScope.NetworkSandbox; CommandScope.Unsandboxed ] do
                                let shell =
                                    { tool "run" ToolEffect.IsolatedWrite TimeSpan.Zero (fun _ _ ->
                                          failtest "child cannot run") with
                                        target = fun _ _ -> Ok(Target.Scope scope)
                                    }

                                let! decision, _ =
                                    HostTools.decide
                                        f.store
                                        f.config
                                        (Some classifier)
                                        (fun _ -> failtest "no charge expected")
                                        ignore
                                        false
                                        child
                                        call
                                        Map.empty
                                        (Some(ToolEffect.IsolatedWrite, Some shell))
                                        CancellationToken.None

                                match decision with
                                | Decision.Deny _ -> ()
                                | other -> failtestf "unexpected %O for %O in %O" other scope mode

                }

            testCaseTask "Auto mode asks for oversized arguments or commands without invoking the classifier"
            <| fun () ->
                task {
                    let long = String('x', 4_097)

                    let classifier: Classifier =
                        fun _ _ -> failtest "oversized actions must never reach the classifier"

                    let run =
                        { tool "run" ToolEffect.HostOrExternal TimeSpan.Zero (fun _ _ ->
                              failtest "oversized actions require approval") with
                            target = fun _ _ -> Ok(Target.Scope CommandScope.NetworkSandbox)
                        }

                    use f =
                        fixture (fun c ->
                            { c with
                                classifier = Some classifier
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ run ]
                                        }
                            })

                    let s = createdIn f (settings PermissionMode.Default)
                    f.model.Reply(fun _ -> turn "oversized" [ call "a" "run" long; call "b" "run" long ])
                    f.model.Reply(fun _ -> turn "waiting" [])
                    send f s.id "go"
                    do! settle f

                    Expect.equal
                        (f.store.Tasks s.id |> List.map _.state)
                        (List.replicate
                            2
                            ((TaskState.Active(ActiveTaskState.WaitingForPermission s.settings.directory))))
                        "both actions require manual approval"

                    let! rejected =
                        AutoClassifier.ofModel
                            (fun _ -> failtest "oversized actions must never reach the model")
                            {
                                settings = s.settings
                                userMessages = []
                                call = call "a" "run" long
                                subject =
                                    {
                                        effect = ToolEffect.HostOrExternal
                                        tool = "run"
                                        target = Target.Scope CommandScope.OfflineSandbox
                                    }
                            }
                            CancellationToken.None

                    Expect.equal rejected (Error "The action is too large for automatic classification.") "refusal"
                }

            testCaseTask "Auto classification preserves the entire action at the size limit and uses the review effort"
            <| fun () ->
                task {
                    let requestArguments = String('a', 4_095) + "!"

                    let model (selected: Settings) =
                        {
                            stream =
                                fun request _ _ ->
                                    Expect.equal
                                        selected.effort
                                        (Some "high")
                                        "adapter receives the chosen review effort"

                                    Expect.equal
                                        request.settings.effort
                                        selected.effort
                                        "request and adapter use the same effort"

                                    match request.messages |> List.exactlyOne |> _.body with
                                    | MessageBody.Input(_, [ Part.Text text ]) ->
                                        Expect.isLessThan text.Length 10_000 "bounded prompt"
                                        Expect.stringContains text "request truncated" "user text marker"

                                        Expect.stringContains text "Shell scope: network" "execution scope"

                                        Expect.stringContains
                                            text
                                            ("Arguments: " + requestArguments)
                                            "complete arguments"
                                    | other -> failtestf "unexpected classifier message: %O" other

                                    Task.FromResult(Ok(turn "ALLOW" []))
                        }

                    let! answer =
                        AutoClassifier.ofModel
                            model
                            {
                                settings =
                                    { settings PermissionMode.Default with
                                        effort = Some "high"
                                    }
                                userMessages = [ String('x', 200_000) ]
                                call = call "call" "shell" requestArguments
                                subject =
                                    {
                                        effect = ToolEffect.HostOrExternal
                                        tool = "shell"
                                        target = Target.Scope CommandScope.NetworkSandbox
                                    }
                            }
                            CancellationToken.None

                    Expect.equal answer (Ok(Verdict.Allow, (turn "ALLOW" []).usage)) "classifier verdict and usage"
                }

            testCaseTask "Auto classifier appends only configured guidance to the baseline"
            <| fun () ->
                task {
                    let request =
                        {
                            settings = settings PermissionMode.Default
                            userMessages = [ "request text" ]
                            call = call "review" "probe" "action text"
                            subject =
                                {
                                    effect = ToolEffect.HostOrExternal
                                    tool = "probe"
                                    target = Target.Nothing
                                }
                        }

                    for policy, expectedSections in
                        [
                            ClassifierPolicy.empty, []
                            { ClassifierPolicy.empty with
                                environment = [ "environment entry" ]
                            },
                            [ "Classifier environment:\n- environment entry" ]
                            {
                                allow = [ "allow entry" ]
                                block = [ "block entry" ]
                                environment = []
                            },
                            [
                                "Classifier allow guidance:\n- allow entry"
                                "Classifier block guidance:\n- block entry"
                            ]
                        ] do
                        let model _ =
                            {
                                stream =
                                    fun review _ _ ->
                                        if expectedSections.IsEmpty then
                                            Expect.equal
                                                review.instructions
                                                AutoClassifier.instructions
                                                "empty baseline stays exact"
                                        else
                                            let expectedEnd = String.concat "\n" expectedSections

                                            Expect.isTrue
                                                (review.instructions.StartsWith(
                                                    AutoClassifier.instructions,
                                                    StringComparison.Ordinal
                                                ))
                                                "baseline precedes guidance"

                                            Expect.isTrue
                                                (review.instructions.EndsWith(expectedEnd, StringComparison.Ordinal))
                                                "nonempty sections retain their order"

                                            Expect.stringContains
                                                review.instructions
                                                "Block guidance takes precedence over allow guidance"
                                                "block precedence"

                                            Expect.stringContains
                                                review.instructions
                                                "within the safety requirements above"
                                                "built-in safety precedence"

                                        Expect.isFalse
                                            (review.instructions.Contains "request text")
                                            "user message stays out of guidance"

                                        Expect.isFalse
                                            (review.instructions.Contains "action text")
                                            "action stays out of guidance"

                                        Expect.isEmpty review.tools "the classifier cannot call tools"
                                        Task.FromResult(Ok(turn "ALLOW\nBLOCK: contradictory" []))
                            }

                        let! classified =
                            AutoClassifier.ofModelWithPolicy policy model request CancellationToken.None

                        Expect.equal classified (Ok(Verdict.Block, (turn "" []).usage)) "extra verdict text blocks"
                }

            testCaseTask "host-scope classification requires a complete exact verdict and warns in trusted instructions"
            <| fun () ->
                task {
                    let request =
                        {
                            settings = settings PermissionMode.Default
                            userMessages = [ "Inspect the project" ]
                            call = call "a" "shell" """{"command":"pwd","description":"model-authored justification"}"""
                            subject =
                                {
                                    effect = ToolEffect.IsolatedWrite
                                    tool = "shell"
                                    target = Target.Scope CommandScope.Unsandboxed
                                }
                        }

                    let allow = turn "ALLOW" []

                    for reply, expected in
                        [
                            allow, Verdict.Allow
                            turn " ALLOW" [], Verdict.Block
                            turn "ALLOW\n" [], Verdict.Block
                            turn "BLOCK: inspect manually" [], Verdict.Block
                            turn "ALLOW" [ call "extra" "shell" "{}" ], Verdict.Block
                            { allow with
                                stop = StopReason.OutputLimit
                            },
                            Verdict.Block
                            { allow with
                                parts = [ Part.Text "ALLOW"; Part.Saved(FileRef "extra", "another part") ]
                            },
                            Verdict.Block
                        ] do
                        let model _ =
                            {
                                stream =
                                    fun review _ _ ->
                                        Expect.isTrue
                                            (review.instructions.StartsWith(
                                                "This command runs as the backend OS user outside the sandbox. It can use the host network, modify files outside the workspace, and access Galatea credentials and host.sock.",
                                                StringComparison.Ordinal
                                            ))
                                            "trusted warning precedes all action text"

                                        Expect.stringContains
                                            review.instructions
                                            "both the action and running it outside the sandbox"
                                            "host scope needs user justification"

                                        Expect.isFalse
                                            (review.instructions.Contains "model-authored justification")
                                            "tool arguments stay outside instructions"

                                        Task.FromResult(Ok reply)
                            }

                        let policy =
                            { ClassifierPolicy.empty with
                                allow = [ "Prefer local inspection when requested." ]
                            }

                        let! verdict =
                            AutoClassifier.ofModelWithPolicy policy model request CancellationToken.None

                        Expect.equal verdict (Ok(expected, reply.usage)) "verdict"
                }

            testCaseTask "all classifier scopes block truncated and tool-bearing ALLOW replies"
            <| fun () ->
                task {
                    for target in
                        [
                            Target.Scope CommandScope.NetworkSandbox
                            Target.Path "/outside/file"
                            Target.Url "https://example.test"
                        ] do
                        for reply in
                            [
                                { turn "ALLOW" [] with
                                    stop = StopReason.OutputLimit
                                }
                                { turn "ALLOW" [ call "extra" "probe" "{}" ] with
                                    stop = StopReason.Natural
                                }
                            ] do
                            let request =
                                {
                                    settings = settings PermissionMode.Default
                                    userMessages = [ "inspect" ]
                                    call = call "review" "probe" "{}"
                                    subject =
                                        {
                                            effect = ToolEffect.ReadOnly
                                            tool = "probe"
                                            target = target
                                        }
                                }

                            let model _ =
                                {
                                    stream = fun _ _ _ -> Task.FromResult(Ok reply)
                                }

                            let! verdict = AutoClassifier.ofModel model request CancellationToken.None

                            Expect.equal
                                verdict
                                (Ok(Verdict.Block, reply.usage))
                                "malformed ALLOW falls back to user approval"
                }

            testCaseTask "a denied ask_user never opens a question"
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                rules =
                                    fun () ->
                                        { Permissions.empty with
                                            deny = [ { tool = "ask_user"; pattern = None } ]
                                        }
                            })

                    let s = createdIn f (settings PermissionMode.Bypass)
                    f.model.Reply(fun _ -> turn "asking" [ call "q1" "ask_user" """{"question":"Ready?"}""" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"
                    do! settle f

                    Expect.isTrue
                        (f.Bodies s.id
                         |> hasResult "q1" (function
                             | TaskReply.Finished(Outcome.Denied _) -> true
                             | _ -> false))
                        "the call is denied"

                    Expect.equal (sessionState f s.id) (Some SessionState.Idle) "the question never opened"
                }

            testCaseTask "ask_user without a question fails at once"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "asking" [ call "q1" "ask_user" """{"options":["a"]}""" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"
                    do! settle f

                    Expect.exists
                        (f.Bodies s.id)
                        (function
                        | MessageBody.Result("q1", TaskReply.Finished(Outcome.Failed _)) -> true
                        | _ -> false)
                        "the call fails with its reason"
                }

            testCaseTask "built-in tools return argument errors for malformed calls"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    let invalidUtf16 = "{\"prompt\":\"" + string (char 0xD800) + "\"}"

                    let invalid =
                        [
                            "agent_spawn", "{", "arguments must be a JSON object."
                            "agent_spawn", "{\"prompt\":\"go\"} trailing", "arguments must be a JSON object."
                            "agent_spawn", invalidUtf16, "arguments must be a JSON object."
                            "agent_spawn", "null", "arguments must be a JSON object."
                            "agent_spawn", "{}", "requires a string 'prompt'."
                            "agent_spawn", """{"prompt":null}""", "requires a string 'prompt'."
                            "agent_spawn", """{"prompt":"\uD800"}""", "requires a string 'prompt'."
                            "agent_spawn", """{"prompt":"go","tools":{}}""", "'tools' must be an array of strings."
                            "agent_spawn",
                            """{"prompt":"go","tools":["read",null]}""",
                            "'tools' must be an array of strings."
                            "agent_spawn", """{"prompt":"go","tools":[5]}""", "'tools' must be an array of strings."
                            "agent_spawn", """{"prompt":"go","workdir":null}""", "invalid field 'workdir'."
                            "agent_spawn", """{"prompt":"go","workdir":" "}""", "invalid field 'workdir'."
                            "agent_spawn", """{"prompt":"go","workdir":"x\u0000y"}""", "invalid field 'workdir'."
                            "agent_spawn", """{"prompt":"go","wait":null}""", "wait must be a boolean."
                            "agent_spawn", """{"prompt":"go","auto_close":1}""", "auto_close must be a boolean."
                            "agent_send", """{"session":"s","message":"go","wait":"true"}""", "wait must be a boolean."
                            "agent_send", "[]", "arguments must be a JSON object."
                            "agent_send", "{}", "requires a string 'session'."
                            "agent_send", """{"session":7,"message":"go"}""", "requires a string 'session'."
                            "agent_send", """{"session":"none"}""", "requires a string 'message'."
                            "agent_send", """{"session":"none","message":[]}""", "requires a string 'message'."
                            "ask_user", "[]", "arguments must be a JSON object."
                            "ask_user", "null", "arguments must be a JSON object."
                            "task_stop", "true", "arguments must be a JSON object."
                            "task_stop", "{}", "requires a string 'task'."
                            "task_stop", """{"task":{}}""", "requires a string 'task'."
                        ]
                        |> List.mapi (fun index (tool, arguments, reason) ->
                            call (string index) tool arguments, Outcome.Failed(tool + " " + reason))

                    f.model.Reply(fun _ -> turn "calling tools" (List.map fst invalid))
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"
                    do! settle f

                    let tasks =
                        f.store.Tasks s.id
                        |> List.map (fun task -> task.callId, task.state)
                        |> Map.ofList

                    Expect.equal tasks.Count invalid.Length "every call recorded one task"

                    for failed, outcome in invalid do
                        Expect.equal tasks[failed.id] (TaskState.Done outcome) failed.arguments

                    Expect.hasLength (f.store.Sessions()) 1 "malformed agent calls never create a child Session"
                }

            testCaseTask "large tool output is saved with a preview"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.model.Reply(fun _ -> turn "reading" [ call "c1" "big" "" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"
                    do! settle f

                    let saved =
                        f.Bodies s.id
                        |> List.pick (function
                            | MessageBody.Result("c1",
                                                 TaskReply.Finished(Outcome.Returned [ Part.Saved(FileRef file, preview) ])) ->
                                Some(file, preview)
                            | _ -> None)

                    Expect.equal (snd saved).Length 2_000 "preview"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(f.store.SessionDirectory s.id, fst saved))).Length
                        50_000
                        "full text saved"

                    Expect.isEmpty
                        (Directory.GetFiles(Path.Combine(f.store.SessionDirectory s.id, "results"), "*.galatea.tmp"))
                        "the saved result leaves no temporary file"
                }

            testCaseTask "a spent budget stops further steps with a notice"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    f.store.UpdateSession(s.id, fun x -> { x with budget = Some 50L }) |> ignore
                    f.model.Reply(fun _ -> turn "first" [])
                    send f s.id "one"
                    do! settle f
                    send f s.id "two"
                    do! settle f

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "The Session budget is spent.")
                        "stopped"

                    Expect.equal f.model.Requests.Length 1 "no second request"
                }

            testCaseTask "a child's spend also charges its root"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    let parentContinued = signal ()

                    let respond (request: ModelRequest) (ct: CancellationToken) =
                        task {
                            match (List.last request.messages).body with
                            | MessageBody.Input(Source.Peer(PeerOrigin.Session id), _) when id = s.id ->
                                do! parentContinued.Task.WaitAsync(ct)
                                return turn "child answer" []
                            | MessageBody.Input(Source.User, _) ->
                                return turn "delegating" [ call "c1" "agent_spawn" """{"prompt":"find it"}""" ]
                            | _ ->
                                parentContinued.TrySetResult() |> ignore
                                return turn "noted" []
                        }

                    for _ in 1..6 do
                        f.model.ReplyAsync respond

                    send f s.id "delegate"
                    do! eventually (fun () -> f.store.Sessions().Length = 2) "child created"
                    do! settle f
                    do! eventually (fun () -> f.model.Requests.Length >= 4) "parent notified"
                    do! settle f
                    let root = (f.store.Session s.id).Value
                    let child = f.store.Sessions() |> List.find (fun x -> x.parent = Some s.id)
                    Expect.equal (Usage.spent child.spent) 110L "the child records its own spend"

                    Expect.equal
                        (Usage.spent root.spent)
                        (110L * int64 f.model.Requests.Length)
                        "the root's spend covers every request in its tree"
                }

            testCaseTask "a child does not step once its root's budget is spent"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    f.store.UpdateSession(
                        s.id,
                        fun x ->
                            { x with
                                budget = Some 100L
                                spent = { Usage.zero with input = 150L }
                            }
                    )
                    |> ignore

                    let child = childOf f s

                    f.model.Reply(fun _ -> turn "unexpected" [])
                    send f child.id "work"

                    do!
                        eventually
                            (fun () ->
                                List.tryLast (f.Bodies child.id) =
                                    Some(MessageBody.Notice "The Session budget is spent."))
                            "the child stops on its root's budget"

                    Expect.isEmpty f.model.Requests "no request is made"
                }
        ]
