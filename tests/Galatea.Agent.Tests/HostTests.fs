module Galatea.Agent.HostTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.TestSupport

let private within = TimeSpan.FromSeconds 10.

let private settings mode =
    { model = "fake"
      effort = None
      directory = "/work"
      tools =
        Set.ofList
            [ "probe"
              "slow"
              "run"
              "big"
              "agent"
              "agent_send"
              "task_stop"
              "ask_user" ]
      mode = mode }

let private turn text calls =
    { model = "fake"
      parts = [ Part.Text text ]
      calls = calls
      reasoning = None
      native = None
      usage =
        { Usage.zero with
            input = 100L
            output = 10L }
      stop =
        (if List.isEmpty calls then
             StopReason.Natural
         else
             StopReason.ToolUse) }

let private call id name arguments =
    { id = id
      name = name
      arguments = arguments }

/// A scripted model: each request is answered by the next responder, which sees the request.
type private FakeModel() =
    let responders =
        ConcurrentQueue<ModelRequest -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>>>()

    let requests = ConcurrentQueue<ModelRequest>()

    member _.Requests = List.ofSeq requests

    member _.Reply(respond: ModelRequest -> AssistantTurn) =
        responders.Enqueue(fun request _ -> Task.FromResult(Ok(respond request)))

    member _.ReplyAsync respond =
        responders.Enqueue(fun request cancellation ->
            task {
                let! answer = respond request cancellation
                return Ok answer
            })

    member _.Fail(error: ProviderError) =
        responders.Enqueue(fun _ _ -> Task.FromResult(Error error))

    member _.Block() =
        responders.Enqueue(fun _ cancellation ->
            task {
                do! Task.Delay(Timeout.Infinite, cancellation)

                return
                    Error
                        { kind = ProviderErrorKind.Other
                          message = "unreachable"
                          started = false
                          retryAfter = None }
            })

    member _.Adapter =
        { stream =
            fun request emit cancellation ->
                requests.Enqueue request

                match responders.TryDequeue() with
                | true, respond ->
                    emit false "delta"
                    respond request cancellation
                | _ ->
                    Task.FromResult(
                        Error
                            { kind = ProviderErrorKind.Other
                              message = "No scripted reply."
                              started = false
                              retryAfter = None }
                    ) }

let private tool name kind inlineWait (run: string -> CancellationToken -> Task<Outcome>) =
    { spec =
        { name = name
          description = name
          schema = "{}" }
      source = "Test adapter"
      kind = kind
      inlineWait = inlineWait
      target =
        fun _ arguments ->
            match kind with
            | ToolKind.Execute -> Ok(Target.Command arguments)
            | _ -> Ok(Target.Path "/work/file")
      run =
        fun context arguments cancellation ->
            context.write "output line\n"
            run arguments cancellation }

let private returned text =
    Task.FromResult(Outcome.Returned [ Part.Text text ])

type private Fixture =
    { directory: string
      store: Store
      host: Host
      model: FakeModel
      events: ConcurrentQueue<Event>
      release: TaskCompletionSource<unit> }

    member this.Bodies(session) =
        this.store.Path session |> List.map _.body

    interface IDisposable with
        member this.Dispose() =
            (this.host :> IDisposable).Dispose()
            (this.store :> IDisposable).Dispose()
            SqliteConnection.ClearAllPools()

            if Directory.Exists this.directory then
                Directory.Delete(this.directory, true)

let private fixture (change: HostConfig -> HostConfig) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-host-" + Guid.NewGuid().ToString("N"))

    let store = Store.Open directory
    let model = FakeModel()
    let events = ConcurrentQueue<Event>()

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let tools =
        [ tool "probe" ToolKind.Read (TimeSpan.FromSeconds 5.) (fun arguments _ -> returned ("probed " + arguments))
          tool "slow" ToolKind.Read (TimeSpan.FromMilliseconds 50.) (fun _ cancellation ->
              task {
                  do! release.Task.WaitAsync cancellation
                  return Outcome.Returned [ Part.Text "slow done" ]
              })
          tool "run" ToolKind.Execute (TimeSpan.FromSeconds 5.) (fun arguments _ -> returned ("ran " + arguments))
          tool "big" ToolKind.Read (TimeSpan.FromSeconds 5.) (fun _ _ -> returned (String('x', 50_000))) ]

    let config =
        { HostConfig.defaults (fun _ -> model.Adapter) tools with
            retryDelays = [ TimeSpan.FromMilliseconds 10.; TimeSpan.FromMilliseconds 10. ]
            publish = events.Enqueue }
        |> change

    { directory = directory
      store = store
      host = new Host(store, config)
      model = model
      events = events
      release = release }

let private createdIn (f: Fixture) settings =
    match f.host.CreateSession settings with
    | Ok session -> session
    | Error message -> failtest message

let private childOf (f: Fixture) (parent: Session) =
    f.store.CreateSession(parent.settings, Some parent.id, None, DateTimeOffset.UtcNow)
    |> Result.defaultWith failtest

let private settle (f: Fixture) =
    task {
        let! idle = f.host.WhenIdle within
        Expect.isTrue idle "host became idle"
    }

let private eventually (check: unit -> bool) message =
    waitUntil within (fun () -> Task.FromResult(check ())) message

let private send (f: Fixture) session text =
    match f.host.Send(session, [ Part.Text text ]) with
    | Ok _ -> ()
    | Error message -> failtest message

let private lastText (bodies: MessageBody list) =
    bodies
    |> List.tryPick (function
        | MessageBody.Assistant turn ->
            turn.parts
            |> List.tryPick (function
                | Part.Text text -> Some text
                | _ -> None)
        | _ -> None)

let private hasResult callId predicate (bodies: MessageBody list) =
    bodies
    |> List.exists (function
        | MessageBody.Result(id, reply) when id = callId -> predicate reply
        | _ -> false)

let private notifications (bodies: MessageBody list) =
    bodies
    |> List.choose (function
        | MessageBody.Input(Source.Task id, parts) -> Some(id, parts)
        | _ -> None)

let private partsText parts =
    parts
    |> List.choose (function
        | Part.Text text -> Some text
        | _ -> None)
    |> String.concat "\n"

let tests =
    testList
        "host"
        [ testList
              "e2e"
              [ testCaseTask "a message produces one model step and the Session goes idle"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "hello back" [])
                        send f s.id "hello"
                        do! settle f

                        Expect.equal
                            (f.Bodies s.id)
                            [ MessageBody.Input(Source.User, [ Part.Text "hello" ])
                              MessageBody.Assistant(turn "hello back" []) ]
                            "conversation"

                        Expect.isTrue
                            (f.events
                             |> Seq.exists (function
                                 | Event.Delta(_, false, "delta") -> true
                                 | _ -> false))
                            "deltas are published"

                        Expect.equal (f.store.Session s.id).Value.spent.output 10L "spend is recorded"
                    }

                testCaseTask "a tool finishing within its inline wait answers in the same step"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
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
                        let s = createdIn f (settings PermissionMode.Default)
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

                        let notes = notifications (f.Bodies s.id)
                        Expect.hasLength notes 1 "one notification"
                        Expect.stringContains (partsText (snd notes.Head)) "slow done" "notification carries the result"
                    }

                testCaseTask "stopping a background task reports an unknown result"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "starting" [ call "c1" "slow" "" ])
                        f.model.Reply(fun _ -> turn "running" [])
                        f.model.Reply(fun _ -> turn "noted the stop" [])
                        send f s.id "go"
                        do! eventually (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "running") "task running"

                        let running = f.store.Tasks s.id |> List.exactlyOne
                        f.host.StopTask running.id

                        do!
                            eventually
                                (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "noted the stop")
                                "stop notifies"

                        do! settle f

                        Expect.equal
                            (f.store.Task running.id).Value.state
                            (TaskState.Done(Outcome.Unknown "Stopped before it finished."))
                            "stopped task outcome"
                    }

                testCaseTask "an undecided command waits for the user and approval runs it in the background"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "make" ])
                        f.model.Reply(fun _ -> turn "asked" [])
                        f.model.Reply(fun _ -> turn "after approval" [])
                        send f s.id "build it"
                        do! settle f

                        let prompt =
                            f.events
                            |> Seq.tryPick (function
                                | Event.PermissionRequested task -> Some task
                                | _ -> None)
                            |> Option.defaultWith (fun () -> failtest "no permission prompt")

                        let waiting = TaskState.WaitingForPermission s.settings.directory
                        Expect.equal prompt.state waiting "task waits in the reviewed directory"

                        let failure =
                            f.host.Answer(prompt.id, true, beforeApprove = (fun () -> Error "Could not save the rule."))

                        Expect.equal
                            failure
                            (Error "Could not save the rule.")
                            "approval reports the persistence failure"

                        Expect.equal (f.store.Task prompt.id).Value.state waiting "failed save leaves the prompt open"

                        Expect.isOk (f.host.Answer(prompt.id, true)) "approval accepted"

                        do!
                            eventually
                                (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "after approval")
                                "approved task notifies"

                        do! settle f

                        Expect.stringContains
                            (partsText (snd (notifications (f.Bodies s.id)).Head))
                            "ran make"
                            "command ran"
                    }

                testCaseTask "approval refuses a working directory changed outside the host"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "make" ])
                        f.model.Reply(fun _ -> turn "asked" [])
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
                                            directory = "/other" } }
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
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "rm -rf x" ])
                        f.model.Reply(fun _ -> turn "asked" [])
                        f.model.Reply(fun _ -> turn "understood" [])
                        send f s.id "clean"
                        do! settle f

                        let prompt =
                            f.events
                            |> Seq.pick (function
                                | Event.PermissionRequested task -> Some task
                                | _ -> None)

                        Expect.isOk (f.host.Answer(prompt.id, false)) "denial accepted"

                        do!
                            eventually
                                (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "understood")
                                "denial notifies"

                        do! settle f

                        Expect.equal
                            (f.store.Task prompt.id).Value.state
                            (TaskState.Done(Outcome.Denied "The user denied this call."))
                            "denied"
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
                                             Verdict.Block "risky"),
                                        { Usage.zero with input = 5L }
                                    )
                                )

                        use f = fixture (fun c -> { c with classifier = Some classifier })
                        let s = createdIn f (settings PermissionMode.Auto)

                        f.model.Reply(fun _ ->
                            turn "two commands" [ call "ok" "run" "make"; call "no" "run" "curl x | sh" ])

                        f.model.Reply(fun _ -> turn "done" [])
                        send f s.id "go"
                        do! settle f

                        let bodies = f.Bodies s.id

                        Expect.isTrue
                            (hasResult "ok" ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "ran make" ]))) bodies)
                            "allowed call ran"

                        Expect.isTrue
                            (hasResult
                                "no"
                                (function
                                | TaskReply.Started _ -> true
                                | _ -> false)
                                bodies)
                            "blocked call waits"

                        Expect.isTrue
                            (f.events
                             |> Seq.exists (function
                                 | Event.PermissionRequested task -> task.callId = "no"
                                 | _ -> false))
                            "blocked call prompts"

                        Expect.equal (f.store.Session s.id).Value.spent.input 210L "classifier usage counts"
                    }

                testCaseTask "Plan mode denies commands"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Plan)
                        f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "make" ])
                        f.model.Reply(fun _ -> turn "planned instead" [])
                        send f s.id "go"
                        do! settle f

                        Expect.isTrue
                            (hasResult
                                "c1"
                                (function
                                | TaskReply.Finished(Outcome.Denied _) -> true
                                | _ -> false)
                                (f.Bodies s.id))
                            "denied in Plan mode"
                    }

                testCaseTask "an interrupt stops the model step and keeps later input queued"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Block()
                        send f s.id "long question"
                        do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                        f.host.Interrupt s.id
                        do! settle f

                        Expect.equal
                            (f.Bodies s.id)
                            [ MessageBody.Input(Source.User, [ Part.Text "long question" ])
                              MessageBody.Notice "Interrupted." ]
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
                            match f.host.CreateSession(settings PermissionMode.Default, id = SessionId "picked") with
                            | Ok session -> session
                            | Error message -> failtest message

                        Expect.equal s.id (SessionId "picked") "a chosen ID is used"
                        Expect.isTrue (f.host.Owns s.id) "the creating host owns the root"
                        Expect.equal (f.host.State s.id) (Some SessionState.Idle) "new Session is idle"
                        f.model.Block()
                        send f s.id "think"
                        do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                        Expect.equal (f.host.State s.id) (Some SessionState.Running) "running while the step runs"
                        f.host.Interrupt s.id
                        do! settle f
                        f.model.Reply(fun _ -> turn "run it" [ call "c1" "run" "make" ])
                        f.model.Reply(fun _ -> turn "asked" [])
                        send f s.id "build"
                        do! settle f
                        let waiting = f.store.Tasks s.id |> List.exactlyOne

                        Expect.equal
                            (f.host.State s.id)
                            (Some(SessionState.WaitingForUser [ waiting.id ]))
                            "an open prompt waits for the user"

                        f.host.Close s.id
                        Expect.equal (f.host.State s.id) (Some SessionState.Closed) "closed"
                        Expect.isNone (f.host.State(SessionId "missing")) "unknown Session"
                    }

                testCaseTask "explicit compaction summarizes the path and refuses while busy"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "answer" [])
                        send f s.id "question"
                        do! settle f
                        f.model.Block()
                        Expect.equal (f.host.Compact s.id) (Ok()) "compaction starts"
                        do! eventually (fun () -> f.model.Requests.Length = 2) "summary request started"
                        Expect.isError (f.host.Compact s.id) "a second compaction is refused while busy"
                        f.host.Interrupt s.id
                        do! settle f

                        Expect.equal
                            (List.last (f.Bodies s.id))
                            (MessageBody.Notice "Compaction interrupted.")
                            "an interrupt stops compaction"

                        f.model.Reply(fun _ -> turn "the summary" [])
                        Expect.equal (f.host.Compact s.id) (Ok()) "compaction starts again"
                        do! settle f

                        Expect.equal
                            (f.Bodies s.id)
                            [ MessageBody.Summary "the summary" ]
                            "the active path starts at the summary"

                        Expect.equal (f.store.Messages s.id).Count 4 "earlier messages are kept"
                        Expect.isEmpty (f.model.Requests |> List.last).tools "the summary request offers no tools"
                    }

                testCaseTask "close marks the entire subtree before cancellation and suppresses late input"
                <| fun () ->
                    task {
                        use f = fixture id
                        let root = createdIn f (settings PermissionMode.Default)
                        let child = childOf f root
                        let grandchild = childOf f child
                        let tree = [ root; child; grandchild ]

                        let prompts =
                            [ for session in [ root; grandchild ] do
                                  let question = call "q" "ask_user" """{"question":"Ready?"}"""
                                  let waiting = f.store.CreateTask(session.id, question, TaskState.WaitingForAnswer)
                                  let now = DateTimeOffset.UtcNow

                                  f.store.Append(session.id, MessageBody.Assistant(turn "waiting" [ question ]), now)
                                  |> ignore

                                  f.store.Append(
                                      session.id,
                                      MessageBody.Result("q", TaskReply.Started(waiting.id, waiting.output)),
                                      now
                                  )
                                  |> ignore

                                  yield waiting.id ]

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
                            Expect.equal (f.host.State session.id) (Some SessionState.Closed) "closed"

                            Expect.isError
                                (f.host.Send(session.id, [ Part.Text "late" ]))
                                "closed Sessions refuse input"
                    }

                testCaseTask "task_stop accepts only tasks of the calling Session and its descendants"
                <| fun () ->
                    task {
                        use f = fixture id
                        let root = createdIn f (settings PermissionMode.Default)
                        let caller = childOf f root
                        let descendant = childOf f caller
                        let sibling = childOf f root
                        let anotherRoot = createdIn f root.settings

                        let foreign =
                            f.store.CreateSession(root.settings, None, None, DateTimeOffset.UtcNow)
                            |> Result.defaultWith failtest

                        let waiting (owner: Session) =
                            f.store
                                .CreateTask(
                                    owner.id,
                                    call "waiting" "run" "blocked",
                                    TaskState.WaitingForPermission owner.settings.directory
                                )
                                .id

                        let authorized = [ waiting caller; waiting descendant ]

                        let unauthorized =
                            [ waiting root; waiting sibling; waiting anotherRoot; waiting foreign ]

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
                                (TaskState.WaitingForPermission root.settings.directory)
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
                                            mode = PermissionMode.Plan } }
                        )
                        |> ignore

                        release.SetResult()
                        do! settle f

                        Expect.isTrue
                            (f.Bodies s.id
                             |> hasResult "execute" (function
                                 | TaskReply.Finished(Outcome.Denied _) -> true
                                 | _ -> false))
                            "the new permission mode denies the call"

                        Expect.isNone (f.store.Tasks s.id |> List.exactlyOne |> _.startedAt) "the adapter did not start"
                    }

                testCaseTask "rate limits that did not start are retried with notice"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)

                        f.model.Fail
                            { kind = ProviderErrorKind.RateLimit
                              message = "slow down"
                              started = false
                              retryAfter = None }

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
                        let s = createdIn f (settings PermissionMode.Default)

                        f.model.Fail
                            { kind = ProviderErrorKind.Unavailable
                              message = "dropped mid-stream"
                              started = true
                              retryAfter = None }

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
                                    contextWindow = (fun _ -> 960L)
                                    reservedOutput = 0L })

                        let s = createdIn f (settings PermissionMode.Default)

                        f.model.Reply(fun _ ->
                            { turn "first answer" [] with
                                usage =
                                    { Usage.zero with
                                        input = 950L
                                        output = 10L } })

                        send f s.id "one"
                        do! settle f
                        f.model.Reply(fun _ -> turn "the summary" [])
                        f.model.Reply(fun _ -> turn "after summary" [])
                        send f s.id "next question"
                        do! settle f

                        let last = f.model.Requests |> List.last

                        Expect.equal
                            (last.messages |> List.map _.body)
                            [ MessageBody.Summary "the summary"
                              MessageBody.Input(Source.User, [ Part.Text "next question" ]) ]
                            "context restarts at the summary with the pending request"

                        let records = f.store.Messages s.id

                        let history =
                            (f.store.Session s.id).Value.head
                            |> Seq.unfold (fun head ->
                                head |> Option.map (fun id -> records[id].body, records[id].parent))
                            |> Seq.toList
                            |> List.rev

                        Expect.equal
                            history
                            [ MessageBody.Input(Source.User, [ Part.Text "one" ])
                              MessageBody.Assistant
                                  { turn "first answer" [] with
                                      usage =
                                          { Usage.zero with
                                              input = 950L
                                              output = 10L } }
                              MessageBody.Summary "the summary"
                              MessageBody.Input(Source.User, [ Part.Text "next question" ])
                              MessageBody.Assistant(turn "after summary" []) ]
                            "the complete parent chain contains the trailing user input once"

                        Expect.equal (lastText (List.rev (f.Bodies s.id))) (Some "after summary") "step continued"
                    }

                testCaseTask "a child agent answers its parent through a notification"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)

                        f.model.Reply(fun request ->
                            if request.messages.Length = 1 then
                                turn "delegating" [ call "c1" "agent" """{"prompt":"find it"}""" ]
                            else
                                failtest "unexpected request")

                        f.model.Reply(fun request ->
                            match request.messages |> List.last |> _.body with
                            | MessageBody.Result _ -> turn "waiting for child" []
                            | MessageBody.Input(Source.Agent _, _) -> turn "found it in child" []
                            | other -> failtestf "unexpected %A" other)

                        f.model.Reply(fun request ->
                            match request.messages |> List.last |> _.body with
                            | MessageBody.Input(Source.Agent _, _) -> turn "found it in child" []
                            | _ -> turn "waiting for child" [])

                        f.model.Reply(fun _ -> turn "parent got it" [])
                        send f s.id "delegate"

                        do!
                            eventually
                                (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "parent got it")
                                "parent notified"

                        do! settle f

                        let child = f.store.Sessions() |> List.find (fun x -> x.parent = Some s.id)
                        Expect.equal child.root s.id "child belongs to the root"

                        Expect.stringContains
                            (partsText (snd (notifications (f.Bodies s.id)).Head))
                            "found it in child"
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
                                                    [ { tool = "*"; pattern = None }
                                                      { tool = "ask_user"; pattern = None } ] } })

                        let s = createdIn f (settings PermissionMode.Plan)

                        f.model.Reply(fun _ ->
                            turn "asking" [ call "q1" "ask_user" """{"question":"Which file?","options":["a","b"]}""" ])

                        f.model.Reply(fun _ -> turn "waiting for the answer" [])
                        f.model.Reply(fun _ -> turn "using b" [])
                        send f s.id "pick one"

                        do!
                            eventually
                                (fun () ->
                                    match f.host.State s.id with
                                    | Some(SessionState.WaitingForUser _) -> true
                                    | _ -> false)
                                "the Session waits for the user, even in Plan mode"

                        let question = f.store.Tasks s.id |> List.find (fun task -> task.name = "ask_user")

                        Expect.isError (f.host.Answer(question.id, true)) "a question is not a permission prompt"
                        Expect.isOk (f.host.Respond(question.id, "b")) "the answer settles the question"

                        do!
                            eventually
                                (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "using b")
                                "the model continues with the answer"

                        Expect.stringContains
                            (partsText (snd (notifications (f.Bodies s.id)).Head))
                            "The user answered: b"
                            "the answer arrives as the task notification"
                    }

                testCaseTask "rewind closes children spawned or woken on the abandoned branch"
                <| fun () ->
                    task {
                        for followUp in [ true; false ] do
                            use f = fixture id
                            let root = createdIn f (settings PermissionMode.Default)
                            f.model.Reply(fun _ -> turn "kept" [])
                            send f root.id "keep this"
                            do! settle f
                            let kept = (f.store.Session root.id).Value.head.Value
                            let retained = childOf f root
                            let now = DateTimeOffset.UtcNow

                            let link (child: Session) =
                                f.store.QueueFromAgent(child.id, kept, root.id, "earlier work", now) |> ignore
                                f.store.AttachQueued child.id |> ignore

                            link retained
                            let existing = if followUp then Some(childOf f root) else None
                            existing |> Option.iter link

                            let action =
                                match existing with
                                | Some child ->
                                    let (SessionId target) = child.id
                                    call "branch" "agent_send" $"""{{"session":"{target}","message":"work"}}"""
                                | None -> call "branch" "agent" """{"prompt":"work"}"""

                            let entered =
                                TaskCompletionSource<CancellationToken>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let finish =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            f.model.Reply(fun _ -> turn "delegate on this branch" [ action ])

                            let respond (request: ModelRequest) cancellation =
                                task {
                                    match (List.last request.messages).body with
                                    | MessageBody.Input(Source.Agent parent, _) when parent = root.id ->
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
                                MessageBody.Input(Source.Agent abandoned.id, [ Part.Text "queued child result" ]),
                                now
                            )
                            |> ignore

                            f.store.Queue(
                                root.id,
                                MessageBody.Input(Source.User, [ Part.Text "queued branch input" ]),
                                now
                            )
                            |> ignore

                            try
                                Expect.isOk (f.host.Rewind(root.id, Some kept)) "rewind succeeds with active child"
                                Expect.isTrue childToken.IsCancellationRequested "the abandoned child loop stops"
                                Expect.isTrue (f.store.Session abandoned.id).Value.closed "abandoned child is closed"
                                Expect.isFalse (f.store.Session retained.id).Value.closed "kept child stays open"
                                Expect.isFalse (f.store.HasQueued root.id) "queued branch input was detached"
                            finally
                                finish.TrySetResult() |> ignore

                            do! settle f

                            Expect.equal
                                (f.store.Session root.id).Value.head
                                (Some kept)
                                "late completion leaves the parent head unchanged"

                            Expect.isFalse (f.store.HasQueued root.id) "late completion did not queue another report"
                            Expect.hasLength f.model.Requests 4 "no stale wake starts a model step"
                    }

                testCaseTask "rewind refuses an active step and cancels abandoned tasks across a summary"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        let slow = call "reused" "slow" ""
                        let question = call "q1" "ask_user" """{"question":"Which file?"}"""

                        f.model.Reply(fun _ -> turn "keep this task" [ slow ])
                        f.model.Reply(fun _ -> turn "working in background" [])
                        send f s.id "keep"

                        let! idle = f.host.WhenStepsIdle within
                        Expect.isTrue idle "the first step ends"
                        let kept = f.store.Tasks s.id |> List.exactlyOne
                        Expect.equal kept.state TaskState.Running "the first task remains active"

                        f.model.Reply(fun _ -> turn "summary" [])
                        Expect.isOk (f.host.Compact s.id) "the first call is behind a summary"
                        let! idle = f.host.WhenStepsIdle within
                        Expect.isTrue idle "compaction ends"
                        let head = (f.store.Session s.id).Value.head

                        f.model.Reply(fun _ -> turn "abandon these tasks" [ slow; question ])
                        f.model.Block()
                        send f s.id "rewind this input"
                        do! eventually (fun () -> f.model.Requests.Length = 5) "the follow-up step starts"

                        Expect.isTrue (f.host.IsStepping s.id) "the prompt coexists with an active step"

                        Expect.equal
                            (f.host.Rewind(s.id, head))
                            (Error "Stop the Session before rewinding it.")
                            "step guard"

                        f.host.Interrupt s.id
                        let! idle = f.host.WhenStepsIdle within
                        Expect.isTrue idle "interrupt stops the step"

                        let abandoned =
                            f.store.Tasks s.id
                            |> List.find (fun task -> task.id <> kept.id && task.name = "slow")

                        let waiting = f.store.Tasks s.id |> List.find (fun task -> task.name = "ask_user")
                        Expect.equal abandoned.state TaskState.Running "interrupt leaves the background task running"
                        Expect.equal waiting.state TaskState.WaitingForAnswer "interrupt leaves the question open"

                        Expect.isOk (f.host.Rewind(s.id, head)) "rewind is allowed while tasks are unfinished"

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

                        Expect.equal (f.store.Task kept.id).Value.state TaskState.Running "pre-summary ancestor kept"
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

                testCaseTask
                    "a pending task cannot start after rewind moves the head and before cancellation reaches it"
                <| fun () ->
                    task {
                        use finishCancellation = new ManualResetEventSlim()

                        let started =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let cancelling =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let releaseSlot =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable ranPending = false

                        let run arguments (token: CancellationToken) =
                            task {
                                if arguments = "hold slot" then
                                    token.Register(fun () ->
                                        cancelling.SetResult()
                                        finishCancellation.Wait within |> ignore)
                                    |> ignore

                                    started.SetResult()
                                    do! releaseSlot.Task.WaitAsync within
                                else
                                    ranPending <- true

                                return Outcome.Returned []
                            }

                        use f =
                            fixture (fun c ->
                                { c with
                                    maxTasks = 1
                                    tools = [ tool "probe" ToolKind.Read TimeSpan.Zero run ] })

                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "running" [ call "first" "probe" "hold slot" ])
                        f.model.Reply(fun _ -> turn "slot held" [])
                        send f s.id "hold the slot"
                        do! started.Task.WaitAsync within
                        let! idle = f.host.WhenStepsIdle within
                        Expect.isTrue idle "the first turn left a running task"

                        f.model.Reply(fun _ -> turn "pending" [ call "second" "probe" "must not run" ])
                        f.model.Reply(fun _ -> turn "queued" [])
                        send f s.id "queue the second task"
                        let! idle = f.host.WhenStepsIdle within
                        Expect.isTrue idle "the second turn left a pending task"

                        let pending = f.store.Tasks s.id |> List.find (fun task -> task.callId = "second")
                        Expect.equal pending.state TaskState.Pending "the only slot is occupied"

                        let rewinding = Task.Run(fun () -> f.host.Rewind(s.id, None))

                        try
                            do! cancelling.Task.WaitAsync within
                            Expect.isNone (f.store.Session s.id).Value.head "rewind already moved the head"
                            releaseSlot.SetResult()

                            do!
                                eventually
                                    (fun () ->
                                        match (f.store.Task pending.id).Value.state with
                                        | TaskState.Done _ -> true
                                        | _ -> false)
                                    "the pending task settles while rewind is still cancelling the first task"

                            Expect.isFalse rewinding.IsCompleted "cancellation has not reached the pending task"

                            Expect.equal
                                (f.store.Task pending.id).Value.state
                                (TaskState.Done Outcome.Cancelled)
                                "cancelled"

                            Expect.isFalse ranPending "the abandoned tool never ran"
                        finally
                            releaseSlot.TrySetResult() |> ignore
                            finishCancellation.Set()

                        let! rewound = rewinding.WaitAsync within
                        Expect.isOk rewound "rewind succeeds"
                        do! settle f
                    }

                testCaseTask "Auto mode asks for oversized arguments or commands without invoking the classifier"
                <| fun () ->
                    task {
                        let long = String('x', 4_097)

                        let classifier: Classifier =
                            fun _ _ -> failtest "oversized actions must never reach the classifier"

                        let run =
                            { tool "run" ToolKind.Execute TimeSpan.Zero (fun _ _ ->
                                  failtest "oversized actions require approval") with
                                target =
                                    fun _ arguments -> Ok(Target.Command(if arguments = "short" then long else "short")) }

                        use f =
                            fixture (fun c ->
                                { c with
                                    classifier = Some classifier
                                    tools = [ run ] })

                        let s = createdIn f (settings PermissionMode.Auto)
                        f.model.Reply(fun _ -> turn "oversized" [ call "a" "run" long; call "b" "run" "short" ])
                        f.model.Reply(fun _ -> turn "waiting" [])
                        send f s.id "go"
                        do! settle f

                        Expect.equal
                            (f.store.Tasks s.id |> List.map _.state)
                            (List.replicate 2 (TaskState.WaitingForPermission s.settings.directory))
                            "both actions require manual approval"

                        let! rejected =
                            AutoClassifier.ofModel
                                (fun _ -> failtest "oversized actions must never reach the model")
                                { settings = s.settings
                                  userMessages = []
                                  call = call "a" "run" long
                                  subject =
                                    { kind = ToolKind.Execute
                                      tool = "run"
                                      target = Target.Command "short" } }
                                CancellationToken.None

                        Expect.equal rejected (Error "The action is too large for automatic classification.") "refusal"
                    }

                testCaseTask
                    "Auto classification preserves the entire action at the size limit and clears Session effort"
                <| fun () ->
                    task {
                        let requestCommand = String('c', 4_095) + "!"
                        let requestArguments = String('a', 4_095) + "!"

                        let model (selected: Settings) =
                            { stream =
                                fun request _ _ ->
                                    Expect.isNone selected.effort "adapter effort is cleared"
                                    Expect.isNone request.settings.effort "request effort is cleared"

                                    match request.messages |> List.exactlyOne |> _.body with
                                    | MessageBody.Input(_, [ Part.Text text ]) ->
                                        Expect.isLessThan text.Length 10_000 "bounded prompt"
                                        Expect.stringContains text "request truncated" "user text marker"
                                        Expect.stringContains text ("Command: " + requestCommand) "complete command"

                                        Expect.stringContains
                                            text
                                            ("Arguments: " + requestArguments)
                                            "complete arguments"
                                    | other -> failtestf "unexpected classifier message: %A" other

                                    Task.FromResult(Ok(turn "ALLOW" [])) }

                        let! answer =
                            AutoClassifier.ofModel
                                model
                                { settings =
                                    { settings PermissionMode.Auto with
                                        effort = Some "high" }
                                  userMessages = [ String('x', 200_000) ]
                                  call = call "call" "shell" requestArguments
                                  subject =
                                    { kind = ToolKind.Execute
                                      tool = "shell"
                                      target = Target.Command requestCommand } }
                                CancellationToken.None

                        Expect.equal answer (Ok(Verdict.Allow, (turn "ALLOW" []).usage)) "classifier verdict and usage"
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
                                                deny = [ { tool = "ask_user"; pattern = None } ] } })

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

                        Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the question never opened"
                    }

                testCaseTask "ask_user without a question fails at once"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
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
                        let s = createdIn f (settings PermissionMode.Default)

                        let invalidUtf16 = "{\"prompt\":\"" + string (char 0xD800) + "\"}"

                        let invalid =
                            [ "agent", "{", "arguments must be a JSON object."
                              "agent", "{\"prompt\":\"go\"} trailing", "arguments must be a JSON object."
                              "agent", invalidUtf16, "arguments must be a JSON object."
                              "agent", "null", "arguments must be a JSON object."
                              "agent", "{}", "requires a string 'prompt'."
                              "agent", """{"prompt":null}""", "requires a string 'prompt'."
                              "agent", """{"prompt":"\uD800"}""", "requires a string 'prompt'."
                              "agent", """{"prompt":"go","tools":{}}""", "'tools' must be an array of strings."
                              "agent",
                              """{"prompt":"go","tools":["read",null]}""",
                              "'tools' must be an array of strings."
                              "agent", """{"prompt":"go","tools":[5]}""", "'tools' must be an array of strings."
                              "agent_send", "[]", "arguments must be a JSON object."
                              "agent_send", "{}", "requires a string 'session'."
                              "agent_send", """{"session":7,"message":"go"}""", "requires a string 'session'."
                              "agent_send", """{"session":"none"}""", "requires a string 'message'."
                              "agent_send", """{"session":"none","message":[]}""", "requires a string 'message'."
                              "ask_user", "[]", "arguments must be a JSON object."
                              "ask_user", "null", "arguments must be a JSON object."
                              "task_stop", "true", "arguments must be a JSON object."
                              "task_stop", "{}", "requires a string 'task'."
                              "task_stop", """{"task":{}}""", "requires a string 'task'." ]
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
                        let s = createdIn f (settings PermissionMode.Default)
                        f.model.Reply(fun _ -> turn "reading" [ call "c1" "big" "" ])
                        f.model.Reply(fun _ -> turn "done" [])
                        send f s.id "go"
                        do! settle f

                        let saved =
                            f.Bodies s.id
                            |> List.pick (function
                                | MessageBody.Result("c1",
                                                     TaskReply.Finished(Outcome.Returned [ Part.Saved(FileRef file,
                                                                                                      preview) ])) ->
                                    Some(file, preview)
                                | _ -> None)

                        Expect.equal (snd saved).Length 2_000 "preview"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(f.store.SessionDirectory s.id, fst saved))).Length
                            50_000
                            "full text saved"
                    }

                testCaseTask "a spent budget stops further steps with a notice"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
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
                        let s = createdIn f (settings PermissionMode.Default)

                        let respond (request: ModelRequest) =
                            match request.messages |> List.map _.body with
                            | MessageBody.Input(Source.User, [ Part.Text "find it" ]) :: _ -> turn "child answer" []
                            | [ MessageBody.Input(Source.User, _) ] ->
                                turn "delegating" [ call "c1" "agent" """{"prompt":"find it"}""" ]
                            | _ -> turn "noted" []

                        for _ in 1..6 do
                            f.model.Reply respond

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
                        let s = createdIn f (settings PermissionMode.Default)

                        f.store.UpdateSession(
                            s.id,
                            fun x ->
                                { x with
                                    budget = Some 100L
                                    spent = { Usage.zero with input = 150L } }
                        )
                        |> ignore

                        let child =
                            f.store.CreateSession(s.settings, Some s.id, None, DateTimeOffset.UtcNow)
                            |> Result.defaultWith failtest

                        f.model.Reply(fun _ -> turn "unexpected" [])
                        send f child.id "work"

                        do!
                            eventually
                                (fun () ->
                                    List.tryLast (f.Bodies child.id) = Some(
                                        MessageBody.Notice "The Session budget is spent."
                                    ))
                                "the child stops on its root's budget"

                        Expect.isEmpty f.model.Requests "no request is made"
                    } ]
          testList
              "integration"
              [ testCaseTask "idle waits handle zero and expiring budgets and can wait again"
                <| fun () ->
                    task {
                        use f = fixture id
                        let s = createdIn f (settings PermissionMode.Default)
                        let! idleBefore = f.host.WhenIdle TimeSpan.Zero
                        Expect.isTrue idleBefore "a zero timeout checks an idle host"

                        f.model.Block()
                        send f s.id "block a step"
                        do! eventually (fun () -> not f.model.Requests.IsEmpty) "the model step started"

                        for timeout in
                            [ TimeSpan.Zero
                              TimeSpan.FromTicks(-1L)
                              TimeSpan.FromTicks(1L)
                              TimeSpan.FromMilliseconds 10. ] do
                            let! idle = f.host.WhenIdle timeout
                            let! stepsIdle = f.host.WhenStepsIdle timeout
                            Expect.isFalse idle "the host still has work at the deadline"
                            Expect.isFalse stepsIdle "a step is still in flight at the deadline"

                        let first = f.host.WhenStepsIdle within
                        let second = f.host.WhenStepsIdle within
                        f.host.Interrupt s.id
                        let! steps = Task.WhenAll [ first; second ]
                        Expect.equal steps [| true; true |] "all waiters observe the step end"
                        do! settle f

                        f.model.Reply(fun _ -> turn "starting" [ call "slow" "slow" "" ])
                        f.model.Reply(fun _ -> turn "step finished" [])
                        f.model.Reply(fun _ -> turn "task finished" [])
                        send f s.id "start a background task"

                        let! stepsIdle = f.host.WhenStepsIdle within
                        let! idle = f.host.WhenIdle TimeSpan.Zero
                        Expect.isTrue stepsIdle "a later step gets its own completion signal"
                        Expect.isFalse idle "the background task is still running"
                        f.release.SetResult()
                        do! settle f
                    }

                testCaseTask "disposing a host releases its root lock even if cancellation throws"
                <| fun () ->
                    task {
                        use f = fixture id

                        for throwOnCancel in [ false; true ] do
                            let root =
                                f.store.CreateSession(
                                    settings PermissionMode.Default,
                                    None,
                                    None,
                                    DateTimeOffset.UtcNow
                                )
                                |> Result.defaultWith failtest

                            let started =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let stopped =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let model _ =
                                { stream =
                                    fun _ _ cancellation ->
                                        task {
                                            use _ =
                                                cancellation.Register(fun () ->
                                                    if throwOnCancel then
                                                        invalidOp "test cancellation callback failed")

                                            try
                                                let waiting = Task.Delay(Timeout.Infinite, cancellation)
                                                started.SetResult()
                                                do! waiting
                                                return Ok(turn "unexpected" [])
                                            finally
                                                stopped.SetResult()
                                        } }

                            let! disposal =
                                task {
                                    try
                                        use host = new Host(f.store, HostConfig.defaults model [])
                                        Expect.isOk (host.Claim root.id) "first host owns the root"
                                        Expect.isOk (host.Send(root.id, [ Part.Text "go" ])) "input admitted"
                                        do! started.Task.WaitAsync within

                                        Expect.isError
                                            (f.host.Claim root.id)
                                            "another host cannot acquire the live lock"

                                        return Ok()
                                    with :? AggregateException as error ->
                                        return Error(error.Flatten().InnerExceptions |> Seq.map _.Message |> List.ofSeq)
                                }

                            let expected =
                                if throwOnCancel then
                                    Error [ "test cancellation callback failed" ]
                                else
                                    Ok()

                            Expect.equal disposal expected "disposal exposes cancellation callback errors"
                            Expect.isTrue stopped.Task.IsCompleted "disposal drains the cancelled step"
                            Expect.isOk (f.host.Claim root.id) "a second host can acquire the released lock"
                    }

                testCaseTask "another process's crash releases ownership and recovery settles its work"
                <| fun () ->
                    task {
                        let directory =
                            Path.Combine(Path.GetTempPath(), "galatea-takeover-" + Guid.NewGuid().ToString("N"))

                        try
                            let root =
                                use store = Store.Open directory

                                match
                                    store.CreateSession(
                                        settings PermissionMode.Default,
                                        None,
                                        None,
                                        DateTimeOffset.UtcNow
                                    )
                                with
                                | Ok session -> session.id
                                | Error message -> failtest message

                            let (SessionId rootText) = root
                            let executable = Environment.ProcessPath |> nonNull
                            let assembly = typeof<Fixture>.Assembly.Location

                            let info =
                                if Path.GetFileNameWithoutExtension(executable) = "dotnet" then
                                    ProcessStartInfo(executable, [ assembly; "--hold-claim"; directory; rootText ])
                                else
                                    ProcessStartInfo(executable, [ "--hold-claim"; directory; rootText ])

                            info.RedirectStandardOutput <- true
                            use child = Process.Start info |> nonNull

                            try
                                let! line = child.StandardOutput.ReadLineAsync().WaitAsync within
                                Expect.equal line "claimed" "child process claimed the root"

                                use store = Store.Open directory
                                use host = new Host(store, HostConfig.defaults (fun _ -> FakeModel().Adapter) [])
                                Expect.isError (host.Claim root) "owned by the other process"

                                child.Kill true
                                do! child.WaitForExitAsync().WaitAsync within

                                Expect.isOk (host.Claim root) "claimed after the crash"

                                let settled =
                                    store.Tasks root
                                    |> List.forall (fun task ->
                                        task.state = TaskState.Done(
                                            Outcome.Unknown "The host stopped before this task finished."
                                        ))

                                Expect.isTrue settled "running task recovered as unknown"
                            finally
                                if not child.HasExited then
                                    child.Kill true
                        finally
                            SqliteConnection.ClearAllPools()

                            if Directory.Exists directory then
                                Directory.Delete(directory, true)
                    } ] ]

/// Child-process entry for the takeover test: claim a root, start a task, report, and wait to be killed.
let holdClaim (directory: string) (root: string) =
    use store = Store.Open directory
    use ownership = (Ownership.TryClaim(store, SessionId root)).Value

    let task =
        store.CreateTask(SessionId root, call "c1" "run" "make", TaskState.Pending)

    store.SetTaskState(task.id, TaskState.Running, DateTimeOffset.UtcNow) |> ignore
    Console.Out.WriteLine "claimed"
    Console.Out.Flush()
    Thread.Sleep Timeout.Infinite
    ignore ownership
    0
