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
    {
        providerProfile = None
        instructions = None
        model = "fake"
        effort = None
        profile = None
        rawPrompt = false
        workspace = Workspace.Dir("/work", WorkspaceAccess.ReadWrite)
        tools =
            Set.ofList
                [
                    "probe"
                    "slow"
                    "run"
                    "big"
                    "agent_spawn"
                    "agent_send"
                    "agent_manage"
                    "task_stop"
                    "ask_user"
                    "session_query"
                ]
        mode = mode
    }

let private turn text calls =
    {
        model = "fake"
        parts = [ Part.Text text ]
        calls = calls
        reasoning = None
        native = None
        usage =
            { Usage.zero with
                input = 100L
                output = 10L
            }
        stop =
            (if List.isEmpty calls then
                 StopReason.Natural
             else
                 StopReason.ToolUse)
    }

let private call id name arguments =
    {
        id = id
        name = name
        arguments = arguments
    }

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
                        {
                            kind = ProviderErrorKind.Other
                            message = "unreachable"
                            started = false
                            retryAfter = None
                        }
            })

    member _.Adapter =
        {
            stream =
                fun request emit cancellation ->
                    requests.Enqueue request

                    match responders.TryDequeue() with
                    | true, respond ->
                        emit false "delta"
                        respond request cancellation
                    | _ ->
                        Task.FromResult(
                            Error
                                {
                                    kind = ProviderErrorKind.Other
                                    message = "No scripted reply."
                                    started = false
                                    retryAfter = None
                                }
                        )
        }

let private tool name kind inlineWait (run: string -> CancellationToken -> Task<Outcome>) =
    {
        spec =
            {
                name = name
                description = name
                schema = "{}"
            }
        source = ToolSource.Local "Test adapter"
        kind = kind
        inlineWait = fun _ -> inlineWait
        target =
            fun _ arguments ->
                match kind with
                | ToolKind.External -> Ok(Target.Command(CommandScope.OfflineSandbox, arguments))
                | _ -> Ok(Target.Path "/work/file")
        run =
            fun context arguments cancellation ->
                context.write "output line\n"
                run arguments cancellation |> ToolResult.fromTask
    }

let private returned text =
    Task.FromResult(Outcome.Returned [ Part.Text text ])

type private Fixture =
    {
        directory: string
        store: Store
        host: Host
        config: HostConfig
        model: FakeModel
        events: ConcurrentQueue<Event>
        release: TaskCompletionSource<unit>
    }

    member this.Bodies(session) =
        this.store.Path session |> List.map _.body

    member this.CloseStore() =
        (this.host :> IDisposable).Dispose()
        (this.store :> IDisposable).Dispose()

    interface IDisposable with
        member this.Dispose() =
            this.CloseStore()
            SqliteConnection.ClearAllPools()

            if Directory.Exists this.directory then
                Directory.Delete(this.directory, true)

let private fixtureWithStore (change: Store -> HostConfig -> HostConfig) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-host-" + Guid.NewGuid().ToString("N"))

    let store = Store.Open directory
    let model = FakeModel()
    let events = ConcurrentQueue<Event>()

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let pathTool name kind =
        { tool name kind TimeSpan.Zero (fun _ _ -> returned "historical file") with
            target = fun _ arguments -> Ok(Target.Path arguments)
        }

    let tools =
        [
            pathTool "fixture_read" ToolKind.Read
            pathTool "fixture_edit" ToolKind.Edit
            tool "probe" ToolKind.Read (TimeSpan.FromSeconds 5.) (fun arguments _ -> returned ("probed " + arguments))
            tool "slow" ToolKind.Read (TimeSpan.FromMilliseconds 50.) (fun _ cancellation ->
                task {
                    do! release.Task.WaitAsync cancellation
                    return Outcome.Returned [ Part.Text "slow done" ]
                })
            tool "run" ToolKind.External (TimeSpan.FromSeconds 5.) (fun arguments _ -> returned ("ran " + arguments))
            tool "big" ToolKind.Read (TimeSpan.FromSeconds 5.) (fun _ _ -> returned (String('x', 50_000)))
        ]

    let config =
        { HostConfig.defaults store (fun _ -> model.Adapter) tools with
            retryDelays = [ TimeSpan.FromMilliseconds 10.; TimeSpan.FromMilliseconds 10. ]
            publish = events.Enqueue
        }
        |> change store

    {
        directory = directory
        store = store
        host = new Host(store, config)
        config = config
        model = model
        events = events
        release = release
    }

let private fixture change = fixtureWithStore (fun _ -> change)

let private acquireWorktree (store: Store) (SessionId child) repo _ =
    let now = DateTimeOffset.UtcNow

    let wt: WorktreeRef =
        {
            id = child
            repoRoot = repo
            path = Path.Combine(store.Directory + "-worktrees", child)
            baseCommit = "base"
        }

    store.RegisterWorktree(wt, None, now)
    |> Result.bind (fun () -> store.ActivateWorktree(wt.id, now))
    |> Result.map (fun () -> wt)
    |> Task.FromResult

let private createdIn (f: Fixture) settings =
    match f.host.CreateSession settings with
    | Ok session -> session
    | Error message -> failtest message

let private childOf (f: Fixture) (parent: Session) =
    let origin =
        (f.store.Session parent.id).Value.head
        |> Option.defaultWith (fun () ->
            f.store.Append(parent.id, MessageBody.Notice "delegate", DateTimeOffset.UtcNow).message.id)

    f.store.CreateSession(
        { parent.settings with
            workspace = Workspace.Dir("/work", WorkspaceAccess.ReadOnly)
        },
        Some parent.id,
        None,
        DateTimeOffset.UtcNow,
        origin = origin
    )
    |> Result.defaultWith failtest

let private settle (f: Fixture) =
    task {
        let! idle = f.host.WhenIdle within
        Expect.isTrue idle "host became idle"
    }

let private expectObservation (f: Fixture) id stage =
    let summary, path = (f.store.ObserveActive id).Value
    let cached = f.host.ObserveSession(id).Value
    let live = f.host.ObserveSession(id, liveInstructions = true).Value

    Expect.equal cached.summary summary stage
    Expect.equal cached.stepping (f.host.IsStepping id) stage
    Expect.equal cached.estimatedTokens (f.host.EstimateCachedContext(summary.session, path)) stage
    Expect.equal live.estimatedTokens (f.host.EstimateContext(summary.session, path)) stage
    cached.estimatedTokens

let private eventually (check: unit -> bool) message =
    waitUntil within (fun _ -> Task.FromResult(check ())) message

let private send (f: Fixture) session text =
    match f.host.Send(session, [ Part.Text text ]) with
    | Ok _ -> ()
    | Error message -> failtest message

let private withUnreadableBody (f: Fixture) (message: Message) action =
    let db = Path.Combine(f.directory, "galatea.sqlite")
    use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
    connection.Open()
    use command = connection.CreateCommand()
    let (MessageId id) = message.id
    command.CommandText <- "UPDATE messages SET body = @body WHERE id = @id;"
    command.Parameters.AddWithValue("@id", id) |> ignore
    let body = command.Parameters.AddWithValue("@body", "invalid JSON")
    Expect.equal (command.ExecuteNonQuery()) 1 "the observation fixture hides one message body"

    try
        action ()
    finally
        body.Value <- StoreJson.encodeBody message.body
        command.ExecuteNonQuery() |> ignore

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

let runCrashHost directory =
    use store = Store.Open directory
    let model = FakeModel()

    let probe =
        tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ cancellation ->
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
        new Host(store, HostConfig.defaults store (fun _ -> model.Adapter) [ probe ])

    let parent =
        host.CreateSession(settings PermissionMode.Bypass, id = SessionId "parent")
        |> Result.defaultWith failtest

    host.Send(parent.id, [ Part.Text "start" ])
    |> Result.defaultWith failtest
    |> ignore

    let ready () =
        store.DirectChildren parent.id
        |> List.exists (fun child ->
            (store.Tasks child.id
             |> List.exists (fun t -> t.name = "probe" && t.state = TaskState.Running))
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

let private batchCase name batches =
    testCaseTask name
    <| fun () ->
        task {
            let calls = List.concat batches

            let signal () =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let started = calls |> List.map (fun (id, _) -> id, signal ()) |> Map.ofList
            let released = calls |> List.map (fun (id, _) -> id, signal ()) |> Map.ofList

            let tools =
                calls
                |> List.map (fun (id, kind) ->
                    let inlineWait =
                        if List.contains (id, kind) (List.last batches) then
                            within
                        else
                            TimeSpan.FromMilliseconds 10.

                    tool id kind inlineWait (fun _ cancellation ->
                        task {
                            started[id].SetResult()
                            do! released[id].Task.WaitAsync cancellation
                            return Outcome.Returned [ Part.Text id ]
                        }))

            use f =
                fixture (fun config ->
                    { config with
                        toolSnapshot =
                            fun () ->
                                { config.toolSnapshot () with
                                    adapters = tools
                                }
                    })

            let settings =
                { settings PermissionMode.Bypass with
                    tools = calls |> List.map fst |> Set.ofList
                }

            let s = createdIn f settings
            f.model.Reply(fun _ -> turn "work" (calls |> List.map (fun (id, _) -> call id id "{}")))
            f.model.Reply(fun _ -> turn "done" [])
            send f s.id "go"

            for batch, later in List.indexed batches do
                for id, _ in later do
                    do! started[id].Task.WaitAsync within

                match List.tryItem (batch + 1) batches with
                | Some next ->
                    let nextStart = next |> List.map (fun (id, _) -> started[id].Task) |> Task.WhenAny
                    let! first = Task.WhenAny(nextStart :> Task, Task.Delay 100)
                    Expect.isFalse (first = nextStart) "the next batch stays blocked after the inline wait expires"
                | None -> ()

                for id, _ in List.rev later do
                    released[id].SetResult()

                    do!
                        eventually
                            (fun () ->
                                f.store.Tasks s.id
                                |> List.exists (fun task ->
                                    task.callId = id
                                    && task.state = TaskState.Done(Outcome.Returned [ Part.Text id ])))
                            ("completed " + id)

            do! settle f

            let results =
                f.Bodies s.id
                |> List.choose (function
                    | MessageBody.Result(id, reply) -> Some(id, reply)
                    | _ -> None)

            Expect.equal
                results
                (calls
                 |> List.map (fun (id, _) -> id, TaskReply.Finished(Outcome.Returned [ Part.Text id ])))
                "results follow the original call order, including tools that finished in reverse order"
        }

let private oldToolOutput = "let path = \"C:\\work\\例.fs\"\n" + String('a', 6_000)

let private seedCompaction (f: Fixture) id recentSize =
    let append body =
        (f.store.Append(id, body, DateTimeOffset.UnixEpoch)).message

    let result callId text =
        MessageBody.Result(callId, TaskReply.Finished(Outcome.Returned [ Part.Text text ]))

    append (MessageBody.Input(Source.User, [ Part.Text "Inspect files" ])) |> ignore

    append (MessageBody.Assistant(turn "" [ call "first" "fixture_read" "first.fs" ]))
    |> ignore

    let old = append (result "first" oldToolOutput)

    append (MessageBody.Assistant(turn "" [ call "second" "fixture_edit" "second.fs" ]))
    |> ignore

    let recent = append (result "second" (String('b', recentSize)))
    append (MessageBody.Notice "Earlier notice") |> ignore
    append (MessageBody.Assistant(turn "first observation" [])) |> ignore

    let head =
        append (
            MessageBody.Assistant
                { turn "latest observation" [] with
                    usage = { Usage.zero with input = 950L }
                }
        )

    old, recent, head

let private summaryWithHistory text =
    MessageBody.Summary(
        text
        + "\n\nQuery earlier messages with session_query SQL, including rows before this summary."
    )

let private expectNoArchive (f: Fixture) id =
    Expect.isFalse
        (Directory.Exists(Path.Combine(f.store.SessionDirectory id, "archive")))
        "compaction creates no archive directory"

let private sessionText (SessionId id) = id
let private messageText (MessageId id) = id

let private historyCalls (f: Fixture) caller arguments =
    task {
        let calls =
            arguments
            |> List.map (fun text -> call (Guid.NewGuid().ToString("N")) "session_query" text)

        f.model.Reply(fun _ -> turn "" calls)
        f.model.Reply(fun _ -> turn "history checked" [])
        send f caller "check history"
        do! settle f

        let bodies = f.Bodies caller

        return
            calls
            |> List.map (fun call ->
                bodies
                |> List.pick (function
                    | MessageBody.Result(id, TaskReply.Finished outcome) when id = call.id -> Some outcome
                    | _ -> None))
    }

module J = JsonOutput

let private sqlCall (sql: string) = J.objectText [ "sql", J.text sql ]

let private historyRows (text: string) =
    (System.Text.Json.JsonElement.Parse text).GetProperty("rows")

let private historyText =
    function
    | Outcome.Returned [ Part.Text text ] -> text
    | outcome -> failtestf "Expected an inline history result, got %O." outcome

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
                        store.CreateSession(currentSettings, None, None, DateTimeOffset.UnixEpoch)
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
                    |> List.find (fun t -> t.name = "probe" && t.state = TaskState.Running)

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
                    tool "probe" ToolKind.Read within (fun _ _ -> failtest "the interrupted effect was replayed")

                use host =
                    new Host(store, HostConfig.defaults store (fun _ -> { stream = adapter }) [ effect ])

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
                        new Host(store, HostConfig.defaults store (fun _ -> { stream = adapter }) [ effect ])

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

let private compactionTests =
    [
        testCase "request preview reads the cold prefix, attached branch and queue without changing the next request"
        <| fun () ->
            let mutable prefix = "first"

            use f =
                fixture (fun config ->
                    { config with
                        instructions = (fun _ _ -> prefix)
                        contextWindow = fun _ -> 12L
                    })

            let s = createdIn f (settings PermissionMode.Ask)
            let now = DateTimeOffset.UtcNow
            let append body = f.store.Append(s.id, body, now).message
            let abandoned = append (MessageBody.Assistant(turn "abandoned" []))
            f.store.MoveHead(s.id, None) |> ignore
            let prior = append (MessageBody.Assistant(turn "prior" []))

            append (
                MessageBody.Result("archived", TaskReply.Finished(Outcome.Returned [ Part.Text(String('x', 500_000)) ]))
            )
            |> ignore

            let boundary = append (MessageBody.Summary "boundary")
            let last = append (MessageBody.Assistant(turn "after summary" []))

            let queued =
                f.store.Queue(s.id, MessageBody.Input(Source.User, [ Part.Text "later" ]), now)
                |> Result.defaultWith failtest

            let before = f.store.PreviewInputs s.id
            let inspect () = f.host.PreviewRequest(s.id).Value
            let first = inspect ()
            Expect.isFalse first.frozen "prefix starts cold"
            Expect.equal first.request.instructions "first" "cold instructions rendered"
            Expect.equal first.session.head (Some last.id) "head before queued input"
            Expect.equal first.summaryBoundary (Some boundary.id) "effective path boundary"
            Expect.equal (first.request.messages |> List.map _.id) [ boundary.id; last.id ] "effective suffix only"
            Expect.equal (first.queuedInputs |> List.map _.id) [ queued.message.id ] "queue kept separate"

            Expect.equal
                (List.map _.messageId first.cacheTurns)
                [ prior.id; last.id ]
                "audit crosses summary and excludes abandoned turns"

            Expect.isFalse
                (first.cacheTurns |> List.exists (fun t -> t.messageId = abandoned.id))
                "abandoned usage excluded"

            Expect.equal first.cacheTurns[1].comparison CacheComparison.Summary "reset recorded"

            Expect.equal
                first.cacheSummary.totalUsage
                (Usage.add (turn "" []).usage (turn "" []).usage)
                "projected usage"

            prefix <- "second"
            let second = inspect ()
            Expect.isFalse second.frozen "read did not freeze"
            Expect.equal second.request.instructions "second" "subsequent cold render observes changes"

            Expect.isTrue
                (Context.needsCompaction second.contextWindow second.reservedOutput second.estimatedInput)
                "compaction would be needed"

            Expect.equal second.cutoff None "read did not pin a cutoff"
            Expect.isFalse second.anchored "stored usage does not install a live anchor"

            Expect.equal
                (f.host.ContextBreakdown(s.id).Value.cacheAudit)
                second.cacheSummary
                "same branch diagnostics in context"

            Expect.equal (f.store.PreviewInputs s.id) before "head and queued input stayed intact"
            Expect.isEmpty f.model.Requests "no model call"

        testCase "context tool groups use structured origins independently of display labels"
        <| fun () ->
            let remote =
                { tool "remote" ToolKind.External TimeSpan.Zero (fun _ _ -> returned "remote") with
                    source = ToolSource.External("fixture", "Remote tools")
                }

            let local =
                { tool "local" ToolKind.Read TimeSpan.Zero (fun _ _ -> returned "local") with
                    source = ToolSource.Local "MCP (misleading label)"
                }

            use f =
                fixture (fun config ->
                    { config with
                        toolSnapshot = fun () -> ToolSnapshot.defaults [ remote; local ]
                    })

            let session =
                createdIn
                    f
                    { settings PermissionMode.Ask with
                        tools = Set.ofList [ "remote"; "local" ]
                    }

            let report = f.host.ContextBreakdown(session.id).Value

            let remoteOnly =
                f.host.PreviewRequest(session.id).Value
                |> fun preview ->
                    { preview with
                        request =
                            { preview.request with
                                tools = [ remote.spec ]
                            }
                    }
                |> Context.breakdown (fun name -> if name = "remote" then Some "fixture" else None)

            Expect.equal report.mcpToolsTokens remoteOnly.mcpToolsTokens "only the structured external group is counted"
            Expect.isGreaterThan report.mcpToolsTokens 0L "custom display labels retain external accounting"

        testCaseTask "microcompaction pins the cutoff across turns without changing retained results"
        <| fun () ->
            task {
                let mutable window = 1_000L

                use f =
                    fixture (fun c ->
                        { c with
                            contextWindow = fun _ -> window
                            reservedOutput = fun _ -> 100L
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            tools = Set.empty
                        }

                let old, recent, head = seedCompaction f s.id 1_200
                expectObservation f s.id "before the microcompaction view is pinned" |> ignore

                f.model.Reply(fun _ -> turn "microscopic" [])
                send f s.id "continue"
                do! settle f

                expectObservation f s.id "the pinned view adjusts costs already in the cache"
                |> ignore

                let first = List.exactlyOne f.model.Requests
                let (MessageId oldId) = old.id

                expectNoArchive f s.id

                let tombstone =
                    $"[Result cleared. session_query SQL: SELECT body FROM messages WHERE id='%s{oldId}']"

                let cleared =
                    { old with
                        body = MessageBody.Result("first", TaskReply.Finished(Outcome.Returned [ Part.Text tombstone ]))
                    }

                Expect.equal first.messages[2] cleared "the result keeps the original message and call identity"
                Expect.equal first.messages[4] recent "recent result stays verbatim"

                let stored =
                    (f.store.Log s.id
                     |> List.filter (fun stored -> not stored.queued)
                     |> List.map (fun stored -> stored.message.id, stored.message)
                     |> Map.ofList)

                Expect.equal stored[old.id] old "the original SQLite result stays available"

                f.model.Reply(fun _ -> turn "second answer" [])
                send f s.id "what next?"
                do! settle f
                expectObservation f s.id "the pinned view persists across an append" |> ignore

                let second = List.last f.model.Requests
                Expect.equal f.model.Requests.Length 2 "both turns reach the model without a summary"

                Expect.equal
                    { second with
                        messages = List.take first.messages.Length second.messages
                    }
                    first
                    "the request prefix is identical"

                expectNoArchive f s.id
                let preview = f.host.PreviewRequest(s.id).Value
                Expect.isTrue preview.frozen "running the step froze the prefix"
                Expect.equal preview.cutoff (Some old.id) "inspection uses the pinned cutoff"
                Expect.equal preview.cleared (Set.singleton old.id) "cleared result reported by identity"
                Expect.equal preview.request.messages[2] cleared "preview matches effective model content"

                let laterStored =
                    (f.store.Log s.id
                     |> List.filter (fun stored -> not stored.queued)
                     |> List.map (fun stored -> stored.message.id, stored.message)
                     |> Map.ofList)

                Expect.equal laterStored[old.id] old "later requests still preserve the SQLite result"

                let rawSecond =
                    second.messages
                    |> List.map (fun message -> if message.id = old.id then old else message)

                Expect.equal
                    (Context.selectMicrocompaction (fun _ -> None) None rawSecond
                     |> Option.map _.cutoff)
                    (Some recent.id)
                    "a sliding cutoff would move"

                window <- 100_000L
                f.model.Reply(fun _ -> turn "private response" [])
                let! answer = f.host.SideQuestion(s.id, "why this result?", CancellationToken.None)
                Expect.equal answer (Ok "private response") "side turn completes"
                let side = List.last f.model.Requests

                Expect.equal
                    { side with
                        messages = side.messages |> List.take preview.request.messages.Length
                    }
                    preview.request
                    "pinned replay preserved"

                let afterSide = f.host.PreviewRequest(s.id).Value

                Expect.equal
                    (afterSide.cutoff, afterSide.frozen, afterSide.request)
                    (preview.cutoff, true, preview.request)
                    "view stays pinned"

                Expect.isOk (f.host.Bind(s.id, fun settings -> Ok { settings with model = "other" })) "rebind model"
                Expect.isTrue (f.host.SyncTools(s.id, Set.add "probe")) "sync tools"
                Expect.equal (f.host.ContextBreakdown(s.id).Value.microcompactedResults) 1 "the cutoff stays pinned"

                expectObservation f s.id "same-head tool changes retain the pinned view"
                |> ignore

                let reader =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            workspace = Workspace.Dir("/reader", WorkspaceAccess.ReadWrite)
                        }

                let! results =
                    historyCalls f reader.id [ sqlCall $"SELECT body FROM messages WHERE id='%s{oldId}'" ]

                let rows = results |> List.exactlyOne |> historyText |> historyRows

                Expect.equal
                    (rows[0].[0].GetString() |> nonNull |> StoreJson.decodeBody)
                    old.body
                    "cleared result SQL returns the original body"

                Expect.isFalse
                    (Directory.Exists(Path.Combine(f.store.SessionDirectory reader.id, "results")))
                    "large history pages produce no saved conversation files"

                expectNoArchive f s.id
                Expect.equal (f.host.Rewind(s.id, Some head.id)) (Ok()) "rewind keeps the original tool results"
                expectObservation f s.id "rewind restores full result costs" |> ignore
                f.model.Reply(fun _ -> turn "after rewind" [])
                send f s.id "branch"
                do! settle f

                let request = List.last f.model.Requests
                Expect.equal request.messages[2] old "the pinned view is cleared by rewind"
            }

        testCaseTask "rebinding or syncing tools invalidates reported input for the old prefix"
        <| fun () ->
            task {
                let mutable prefix = ""

                use f =
                    fixture (fun c ->
                        { c with
                            instructions = fun s _ -> prefix + defaultArg s.settings.instructions ""
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            tools = Set.empty
                        }

                let report () = f.host.ContextBreakdown(s.id).Value

                let establishAnchor () =
                    task {
                        f.model.Reply(fun _ -> turn "answer" [])
                        send f s.id "question"
                        do! settle f
                        Expect.isTrue (report ()).anchoredToReported "the unpinned turn establishes trust"
                    }

                let expectStructural change =
                    let current, path = (f.store.ActivePath s.id).Value

                    let tools =
                        (f.config.toolSnapshot ()).adapters
                        |> List.map _.spec
                        |> List.filter (fun spec -> current.settings.tools.Contains spec.name)

                    let expected =
                        Context.estimateInput
                            None
                            (f.config.instructions current (tools |> List.map _.name |> Set.ofList)).Length
                            tools
                            path

                    let actual = report ()
                    Expect.isFalse actual.anchoredToReported change
                    Expect.equal actual.estimatedInput expected change

                for name, change in
                    [
                        "provider",
                        fun s ->
                            { s with
                                providerProfile = Some "other"
                            }
                        "model", fun s -> { s with model = "other" }
                        "effort", fun s -> { s with effort = Some "high" }
                        "directory",
                        fun s ->
                            { s with
                                workspace = Workspace.Dir("/elsewhere", WorkspaceAccess.ReadWrite)
                            }
                        "tools", fun s -> { s with tools = Set.singleton "probe" }
                        "mode", fun s -> { s with mode = PermissionMode.Bypass }
                        "instructions",
                        fun s ->
                            { s with
                                instructions = Some "additional session instructions"
                            }
                    ] do
                    do! establishAnchor ()
                    Expect.isOk (f.host.Bind(s.id, change >> Ok)) name
                    expectStructural name

                do! establishAnchor ()
                Expect.isOk (f.host.Bind(s.id, Ok)) "same settings"
                Expect.isTrue (report ()).anchoredToReported "an unchanged binding retains trust"
                Expect.isTrue (f.host.SyncTools(s.id, Set.add "big")) "sync adds a tool"
                expectStructural "the estimate includes the new tool"

                do! establishAnchor ()
                prefix <- "refreshed instructions"
                Expect.isTrue (f.host.SyncTools(s.id, id)) "sync keeps the same tool names"
                expectStructural "the estimate includes the refreshed instructions"
            }

        for sync in [ false; true ] do
            let change = if sync then "instruction refresh" else "model rebind"

            testCaseTask ($"an in-flight turn cannot restore reported input after %s{change}")
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Ask)

                    f.model.Reply(fun _ ->
                        if sync then
                            Expect.isTrue (f.host.SyncTools(s.id, id)) change
                        else
                            Expect.isOk
                                (f.host.Bind(s.id, fun settings -> Ok { settings with model = "other" }))
                                change

                        turn "old request" [])

                    send f s.id "question"
                    do! settle f

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Assistant(turn "old request" []))
                        "turn commits"

                    Expect.isFalse (f.host.ContextBreakdown(s.id).Value.anchoredToReported) "old usage stays untrusted"
                }

        for manual in [ false; true ] do
            let mode = if manual then "manual" else "normal"

            testCaseTask ($"restarted host admits %s{mode} compaction from the full replay and rebuilds its anchor")
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                contextWindow = fun _ -> 1_000L
                                reservedOutput = fun _ -> 100L
                            })

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Ask with
                                tools = Set.empty
                            }

                    let old, _, _ = seedCompaction f s.id 1_200

                    f.model.Reply(fun _ ->
                        { turn "small reply" [] with
                            usage = { Usage.zero with input = 10L }
                        })

                    send f s.id "continue"
                    do! settle f
                    let pinned = List.exactlyOne f.model.Requests
                    Expect.notEqual pinned.messages[2] old "first host sent a placeholder"

                    Expect.isFalse
                        (f.host.ContextBreakdown(s.id).Value.anchoredToReported)
                        "pinned usage stays untrusted"

                    let window = 300L
                    f.CloseStore()
                    use reopened = Store.Open f.directory

                    use host =
                        new Host(
                            reopened,
                            { f.config with
                                contextWindow = fun _ -> window
                            }
                        )

                    let restarted = { f with host = host; store = reopened }
                    let current, path = reopened.ActivePath(s.id).Value
                    let report () = host.ContextBreakdown(s.id).Value
                    let structural = Context.estimateInput None 0 [] path
                    let prompt = HostModel.compactionPrompt f.config current Loop.compactionInstructions
                    let stale = Context.estimateInput current.head 0 [] (path @ [ prompt ])
                    Expect.isLessThan (stale + 100L) window "stale usage would admit even the manual prefix"
                    Expect.isGreaterThan structural window "full replay exceeds the window"
                    Expect.isFalse (report ()).anchoredToReported "restart has no trusted turn"
                    Expect.equal (report ()).estimatedInput structural "breakdown sees the entire tool result"
                    Expect.equal (host.EstimateContext(current, path)) structural "live estimate"
                    Expect.equal (host.EstimateCachedContext(current, path)) structural "cached estimate"

                    f.model.Reply(fun _ -> turn "short summary" [])

                    if manual then
                        Expect.isOk (host.Compact s.id) "manual compaction starts"
                        do! settle restarted
                        let lean = List.exactlyOne f.model.Requests.Tail
                        Expect.equal lean.messages.Head path.Head "full history goes to the lean request"
                        Expect.equal lean.messages[2] old "lean manual request sees the original result"
                        Expect.isFalse (report ()).anchoredToReported "summary usage cannot supply an anchor"

                    f.model.Reply(fun _ -> turn "after summary" [])
                    send restarted s.id "next"
                    do! settle restarted

                    match f.model.Requests.Tail with
                    | [ summary; normal ] ->
                        Expect.equal summary.instructions Loop.compactionInstructions "first request was a lean summary"

                        match normal.messages.Head.body with
                        | MessageBody.Summary _ -> ()
                        | other -> failtestf "Expected normal replay after summary, got %O." other
                    | requests -> failtestf "Expected summary then normal request, got %d." requests.Length

                    Expect.isTrue (report ()).anchoredToReported "the new unpinned normal turn establishes trust"

                    Expect.equal
                        (host.EstimateContext(current, path))
                        structural
                        "a path without the trusted ID uses structural costs"

                    Expect.isOk (host.Rewind(s.id, current.head)) "rewind onto the pre-summary history"
                    Expect.isFalse (report ()).anchoredToReported "the abandoned turn cannot anchor the rewound branch"
                    Expect.equal (report ()).estimatedInput structural "the old pinned reply is still untrusted"
                }

        testCaseTask "microcompaction falls through at eighty percent and the summary records touched files"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            contextWindow = fun _ -> 1_000L
                            reservedOutput = fun _ -> 100L
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            tools = Set.empty
                        }

                let old, _, _ = seedCompaction f s.id 2_500

                f.model.Reply(fun _ -> turn "file work" [])

                f.model.Reply(fun _ ->
                    { turn "after summary" [] with
                        usage = { Usage.zero with input = 925L }
                    })

                send f s.id "pending question"
                do! settle f

                let summarize, resumed =
                    match f.model.Requests with
                    | [ summarize; resumed ] -> summarize, resumed
                    | requests -> failtestf "Expected summary and resumed request, got %d." requests.Length

                Expect.equal summarize.instructions Loop.compactionInstructions "the model performs full compaction"
                Expect.isEmpty summarize.tools "the proactive summary offers no tools"
                let candidate = summarize.messages |> List.take (summarize.messages.Length - 1)
                let estimate = Context.estimateInput None 0 [] candidate + 100L

                Expect.isTrue
                    (estimate >= 800L && estimate < 1_000L)
                    "this candidate fits the window but misses the target"

                expectNoArchive f s.id
                Expect.notEqual candidate[2] old "the summary request has a microcompacted result"

                Expect.equal
                    (resumed.messages |> List.map _.body)
                    [
                        summaryWithHistory
                            "file work\n\nRecently referenced files:\n- second.fs\n- first.fs\n\nNewest completed exchange:\nUser: Inspect files\nAssistant: first observation\nAssistant: latest observation"
                        MessageBody.Input(Source.User, [ Part.Text "pending question" ])
                    ]
                    "the summary preserves file recency and keeps the pending question"

                let stored =
                    (f.store.Log s.id
                     |> List.filter (fun stored -> not stored.queued)
                     |> List.map (fun stored -> stored.message.id, stored.message)
                     |> Map.ofList)

                Expect.equal stored[old.id] old "full compaction keeps original tool results in history"
                let current = (f.store.Session s.id).Value

                expectObservation f s.id "persistent compaction and the resumed turn replace cached costs"
                |> ignore

                Expect.isGreaterThan
                    (f.host.EstimateContext(current, f.store.Path s.id))
                    925L
                    "the cleared cutoff restores provider-anchored estimation"
            }

        testCaseTask "instructions freeze per Session and refresh after summary, rewind, or workdir bind"
        <| fun () ->
            task {
                let mutable prefix = "original"
                let mutable reads = 0

                use f =
                    fixture (fun c ->
                        { c with
                            instructions =
                                fun current _ ->
                                    reads <- reads + 1
                                    prefix + " " + current.settings.directory.Value
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                let other = createdIn f s.settings

                let reply id =
                    task {
                        f.model.Reply(fun _ -> turn "answer" [])
                        send f id "question"
                        do! settle f
                        return (List.last f.model.Requests).instructions
                    }

                let! first = reply s.id
                let firstHead = (f.store.Session s.id).Value.head
                prefix <- "workspace instructions changed"

                Expect.equal
                    (f.host.InstructionLength((f.store.Session s.id).Value))
                    first.Length
                    "estimate uses frozen length"

                Expect.equal (f.host.Bind(s.id, fun s -> Ok { s with model = "other-model" })) (Ok()) "model can change"
                let! second = reply s.id
                Expect.equal second first "ordinary turns and model binding keep the exact prefix"
                Expect.equal reads 1 "frozen text does not invoke supplier"

                let! separate = reply other.id
                Expect.equal separate (prefix + " /work") "a separate Session gets its own prefix in the same workdir"

                f.model.Fail
                    {
                        kind = ProviderErrorKind.Other
                        message = "failed summary"
                        started = false
                        retryAfter = None
                    }

                Expect.equal (f.host.Compact s.id) (Ok()) "failed compaction starts"
                do! settle f
                let! afterFailure = reply s.id
                Expect.equal afterFailure first "a failed compaction keeps the snapshot"

                f.model.Fail
                    {
                        kind = ProviderErrorKind.ContextLimit
                        message = "window"
                        started = false
                        retryAfter = None
                    }

                f.model.Reply(fun _ -> turn "summary" [])
                let! afterSummary = reply s.id
                Expect.equal afterSummary (prefix + " /work") "successful reactive Summary refreshes the prefix"

                prefix <- "after rewind"
                Expect.equal (f.host.Rewind(s.id, firstHead)) (Ok()) "rewind succeeds"
                let! rewound = reply s.id
                Expect.equal rewound (prefix + " /work") "rewind refreshes the prefix"

                prefix <- "after bind"

                Expect.equal
                    (f.host.Bind(
                        s.id,
                        fun s ->
                            Ok
                                { s with
                                    workspace = Workspace.Dir("/elsewhere", WorkspaceAccess.ReadWrite)
                                }
                    ))
                    (Ok())
                    "workdir changes"

                let! bound = reply s.id
                Expect.equal bound (prefix + " /elsewhere") "new workdir refreshes the prefix"
            }
    ]

let private compactionFallbackTests =
    let contextLimit started =
        {
            kind = ProviderErrorKind.ContextLimit
            message = "window exceeded"
            started = started
            retryAfter = None
        }

    let invalidTurns =
        [
            turn "call instead" [ call "bad" "probe" "{}" ]
            turn "  \t" []
            { turn "partial output" [] with
                stop = StopReason.OutputLimit
            }
            { turn "partial context" [] with
                stop = StopReason.ContextLimit
            }
            { turn "incomplete tool use" [] with
                stop = StopReason.ToolUse
            }
            { turn "partial reply" [] with
                stop = StopReason.Other "pause_turn"
            }
        ]

    [
        testCaseTask "side questions refuse queued, suspended and unpaired work and release normal wakes"
        <| fun () ->
            task {
                use f = fixture id
                let root = createdIn f (settings PermissionMode.Ask)
                let s = childOf f root

                let ask session =
                    f.host.SideQuestion(session, "side question", CancellationToken.None)

                f.model.ReplyAsync(fun _ cancellation ->
                    task {
                        do! f.release.Task.WaitAsync cancellation
                        return turn "" [ call "discard" "probe" "{}" ]
                    })

                let side = ask s.id
                do! eventually (fun () -> f.model.Requests.Length = 1) "side provider started"
                let! busy = ask s.id
                Expect.isError busy "busy slot rejected"
                let before = f.host.PreviewRequest(s.id).Value
                Expect.isFalse before.frozen "side turn did not install cold prefix"
                Expect.isEmpty before.request.messages "question was transient"
                f.model.Reply(fun _ -> turn "ordinary reply" [])
                send f s.id "normal input"
                f.release.SetResult()
                let! rejected = side
                Expect.isError rejected "tool call rejected"
                do! settle f

                Expect.equal
                    (f.Bodies s.id)
                    [
                        MessageBody.Input(Source.User, [ Part.Text "normal input" ])
                        MessageBody.Assistant(turn "ordinary reply" [])
                    ]
                    "ordinary wake ran once"

                Expect.isEmpty (f.store.Tasks s.id) "side call never dispatched"

                for session in [ s.id; root.id ] do
                    Expect.equal
                        (f.store.Session session).Value.spent
                        (Usage.add (turn "" []).usage (turn "" []).usage)
                        "discarded turn charged including root"

                let callsBeforeRefusals = f.model.Requests.Length
                let queued = createdIn f (settings PermissionMode.Ask)

                f.store.Queue(queued.id, MessageBody.Input(Source.User, [ Part.Text "queued" ]), DateTimeOffset.UtcNow)
                |> Result.defaultWith failtest
                |> ignore

                let! refused = ask queued.id
                Expect.isError refused "queued work rejected"
                let orphan = createdIn f (settings PermissionMode.Ask)

                f.store.Append(
                    orphan.id,
                    MessageBody.Assistant(turn "" [ call "missing" "probe" "{}" ]),
                    DateTimeOffset.UtcNow
                )
                |> ignore

                let! refused = ask orphan.id
                Expect.isError refused "unanswered call rejected"
                let waiting = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"continue?"}""" ])
                send f waiting.id "ask me"
                do! settle f
                Expect.isTrue (f.host.PreviewRequest(waiting.id).Value.suspended) "suspended after step completed"
                let! refused = ask waiting.id
                Expect.isError refused "suspended turn rejected"

                Expect.hasLength
                    f.model.Requests
                    (callsBeforeRefusals + 1)
                    "only the ordinary waiting turn contacted the provider"
            }

        testCaseTask "side questions enforce both budget gates and refuse oversized or incomplete turns"
        <| fun () ->
            task {
                let mutable window = 500_000L

                use f =
                    fixture (fun config ->
                        { config with
                            contextWindow = fun _ -> window
                        })

                let root = createdIn f (settings PermissionMode.Ask)
                let child = childOf f root

                let ask () =
                    f.host.SideQuestion(child.id, "private", CancellationToken.None)

                for id in [ root.id; child.id ] do
                    f.store.UpdateSession(id, fun s -> { s with budget = Some 0L }) |> ignore
                    let! result = ask ()
                    Expect.isError result "root and child budget each gate the call"
                    f.store.UpdateSession(id, fun s -> { s with budget = None }) |> ignore

                window <- 1L
                let! result = ask ()
                Expect.isError result "overfull request refused"
                Expect.isEmpty f.model.Requests "admission failures do not call the provider"
                window <- 500_000L

                for rejected in
                    [
                        { turn "partial" [] with
                            stop = StopReason.OutputLimit
                        }
                        turn "  " []
                    ] do
                    f.model.Reply(fun _ -> rejected)
                    let! result = ask ()
                    Expect.isError result "discard incomplete or blank answer"

                Expect.equal
                    (f.store.Session child.id).Value.spent
                    (Usage.add (turn "" []).usage (turn "" []).usage)
                    "both unusable turns charged"

                Expect.isEmpty (f.store.Log child.id) "no transcript rows after rejection"
            }

        testCaseTask "side questions retry unstarted overload without publishing a main retry"
        <| fun () ->
            task {
                use f =
                    fixture (fun config ->
                        { config with
                            retryDelays = [ TimeSpan.Zero ]
                        })

                let root = createdIn f (settings PermissionMode.Ask)

                let error =
                    {
                        kind = ProviderErrorKind.Unavailable
                        message = "busy"
                        started = false
                        retryAfter = None
                    }

                f.model.Fail error
                f.model.Reply(fun _ -> turn "answer" [])
                let! answer = f.host.SideQuestion(root.id, "try again", CancellationToken.None)
                Expect.equal answer (Ok "answer") "transient failure retried"
                Expect.hasLength f.model.Requests 2 "one retry"

                Expect.isFalse
                    (f.events
                     |> Seq.exists (function
                         | Event.Retry _ -> true
                         | _ -> false))
                    "no main retry event"

                f.model.Fail { error with started = true }
                let! failed = f.host.SideQuestion(root.id, "already started", CancellationToken.None)
                Expect.isError failed "failed after generation"
                Expect.hasLength f.model.Requests 3 "no retry after starting"
            }

        testCaseTask "side question interruption charges a late return and keeps the original session"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                let before = f.host.PreviewRequest(s.id).Value

                f.model.ReplyAsync(fun _ cancel ->
                    task {
                        use _onCancel = cancel.Register(fun () -> f.release.TrySetResult() |> ignore)
                        do! f.release.Task.WaitAsync within
                        return turn "late answer" []
                    })

                let answer = f.host.SideQuestion(s.id, "side", CancellationToken.None)
                do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                f.host.Interrupt s.id
                let! rejected = answer
                Expect.isError rejected "stop cancels side question"
                let after = f.host.PreviewRequest(s.id).Value

                Expect.equal
                    { after with
                        session =
                            { after.session with
                                spent = before.session.spent
                            }
                    }
                    before
                    "only spend changed"

                Expect.equal after.session.spent (turn "" []).usage "late completion charged"
                Expect.sequenceEqual f.events [ Event.SessionChanged s.id ] "only the step release is published"
            }

        testCaseTask "manual compaction reuses frozen instructions, ordered tools and the pinned message prefix"
        <| fun () ->
            task {
                let mutable instructions = "first instructions"

                use f =
                    fixture (fun c ->
                        { c with
                            contextWindow = fun _ -> 1_000L
                            reservedOutput = fun _ -> 100L
                            instructions = fun _ _ -> instructions
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            tools = set [ "run"; "probe" ]
                        }

                let old, _, _ = seedCompaction f s.id 1_200

                let answer =
                    { turn "answer" [] with
                        usage = { Usage.zero with input = 2_000L }
                    }

                f.model.Reply(fun _ -> answer)
                send f s.id "continue"
                do! settle f

                let normal = List.exactlyOne f.model.Requests
                let latest = List.last (f.store.Path s.id)
                instructions <- "changed instructions"
                f.model.Reply(fun _ -> turn "summary" [])
                Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                do! settle f

                let candidate = List.item 1 f.model.Requests
                let prompt = List.last candidate.messages
                Expect.equal (normal.tools |> List.map _.name) [ "probe"; "run" ] "normal tool order"
                Expect.notEqual normal.messages[2] old "normal turn pinned the cutoff"

                Expect.equal
                    candidate
                    { normal with
                        messages = normal.messages @ [ latest; prompt ]
                    }
                    "prefix identity"

                Expect.equal
                    prompt.body
                    (MessageBody.Input(Source.System "compaction", [ Part.Text Loop.compactionInstructions ]))
                    "structured summary prompt"

                Expect.stringContains Loop.compactionInstructions "summary text only" "requires a text response"
                Expect.stringContains Loop.compactionInstructions "do not call any tools" "forbids tool use"

                f.model.Reply(fun _ -> turn "resumed" [])
                send f s.id "next"
                do! settle f

                Expect.equal
                    (List.last f.model.Requests).instructions
                    instructions
                    "successful compaction refreshes the snapshot"
            }

        testCaseTask "manual compaction counts the appended prompt and reserved output at exact admission capacity"
        <| fun () ->
            task {
                let mutable window = 10_000L
                let reserved = 100L

                use f =
                    fixture (fun c ->
                        { c with
                            contextWindow = fun _ -> window
                            reservedOutput = fun _ -> reserved
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "answer" [])
                send f s.id "question"
                do! settle f

                let normal = List.exactlyOne f.model.Requests
                let path = f.store.Path s.id

                let prompt =
                    { path.Head with
                        body = MessageBody.Input(Source.System "compaction", [ Part.Text Loop.compactionInstructions ])
                    }

                let estimate = Context.estimate (f.store.Session s.id).Value.head

                let input =
                    estimate
                        { normal with
                            messages = path @ [ prompt ]
                        }

                window <- input + reserved
                Expect.isLessThan input window "the input alone fits"

                Expect.isLessThan
                    (estimate { normal with messages = path } + reserved)
                    window
                    "the path without the prompt fits"

                f.model.Reply(fun _ -> turn "summary" [])
                Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                do! settle f
                let summary = List.exactlyOne f.model.Requests.Tail
                Expect.isEmpty summary.tools "goes directly to the lean request"
                Expect.equal summary.instructions Loop.compactionInstructions "dedicated instructions"
            }

        testCaseTask "manual prefix failures fall back once, charge every returned turn and never dispatch"
        <| fun () ->
            task {
                for invalid in None :: List.map Some invalidTurns do
                    use f = fixture id
                    let root = createdIn f (settings PermissionMode.Ask)
                    let child = childOf f root

                    f.store.Append(child.id, MessageBody.Notice "history", DateTimeOffset.UnixEpoch)
                    |> ignore

                    let discarded =
                        {
                            input = 44L
                            output = 9L
                            cacheRead = 17L
                            cacheWrite = 4L
                        }

                    let accepted =
                        {
                            input = 21L
                            output = 6L
                            cacheRead = 8L
                            cacheWrite = 2L
                        }

                    match invalid with
                    | None -> f.model.Fail(contextLimit false)
                    | Some turn -> f.model.Reply(fun _ -> { turn with usage = discarded })

                    f.model.Reply(fun _ ->
                        { turn "usable" [] with
                            usage = accepted
                        })

                    Expect.isOk (f.host.Compact child.id) "manual compaction starts"
                    do! settle f

                    let prefix, lean =
                        match f.model.Requests with
                        | [ prefix; lean ] -> prefix, lean
                        | requests -> failtestf "Expected prefix and lean requests, got %d." requests.Length

                    Expect.isNonEmpty prefix.tools "the child offers its usual tools"
                    Expect.isEmpty lean.tools "fallback offers no tools"
                    Expect.equal lean.instructions Loop.compactionInstructions "dedicated instructions"
                    Expect.equal lean.messages.Head prefix.messages.Head "fallback starts with the same history"

                    Expect.equal
                        (f.Bodies child.id)
                        [ summaryWithHistory "usable" ]
                        "only the accepted summary is committed"

                    let expected =
                        if invalid.IsSome then
                            Usage.add discarded accepted
                        else
                            accepted

                    for id in [ child.id; root.id ] do
                        Expect.equal (f.store.Session id).Value.spent expected "each returned turn is charged once"

                    Expect.isEmpty (f.store.Tasks child.id) "no tool was dispatched"

                    Expect.isFalse
                        (f.events
                         |> Seq.exists (function
                             | Event.Delta _ -> true
                             | _ -> false))
                        "no speculative summary is streamed"
            }

        testCaseTask "root compaction retries a shorter suffix even when its synthetic prefix costs more"
        <| fun () ->
            task {
                let mutable stops = 0

                use f =
                    fixture (fun c ->
                        { c with
                            stop =
                                fun _ _ _ ->
                                    stops <- stops + 1
                                    Task.FromResult(Ok())
                        })

                let s = createdIn f (settings PermissionMode.Ask)

                let append body =
                    (f.store.Append(s.id, body, DateTimeOffset.UnixEpoch)).message

                let first = append (MessageBody.Input(Source.User, [ Part.Text "x" ]))
                let last = append (MessageBody.Assistant(turn "y" []))
                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Reply(fun _ -> turn "complete" [])
                Expect.isOk (f.host.Compact(s.id, "preserve the decisions")) "root compaction starts"
                do! settle f

                match f.model.Requests with
                | [ _; lean; reduced ] ->
                    for candidate in [ f.model.Requests.Head; lean; reduced ] do
                        Expect.stringContains
                            (Transcript.formatBody (List.last candidate.messages).body)
                            "Summary focus: preserve the decisions"
                            "focus survives every attempt"

                    let prompt = List.last lean.messages
                    Expect.equal lean.messages [ first; last; prompt ] "full lean request"
                    Expect.equal reduced.messages.Head.id (MessageId "compaction-prefix") "synthetic user prefix"
                    Expect.equal reduced.messages.Tail [ last; prompt ] "the retained original suffix"

                    Expect.isNone
                        (Context.trimForCompaction [ reduced.messages.Head; last ])
                        "no shorter suffix remains"

                    Expect.isGreaterThan
                        (Context.estimate None reduced)
                        (Context.estimate None lean)
                        "token estimate increases"
                | other -> failtestf "Expected prefix, lean and trimmed requests, got %d." other.Length

                Expect.equal
                    (f.Bodies s.id)
                    [
                        summaryWithHistory "complete\n\nNewest completed exchange:\nUser: x\nAssistant: y"
                    ]
                    "the trimmed retry succeeded"

                Expect.equal stops 0 "manual compaction bypasses the root Stop hook"
            }

        testCaseTask "oversized manual prefix leaves unsent instructions unfrozen"
        <| fun () ->
            task {
                let mutable rendered = "before"
                let mutable window = 100L

                use f =
                    fixture (fun c ->
                        { c with
                            instructions = fun _ _ -> rendered
                            contextWindow = fun _ -> window
                            reservedOutput = fun _ -> 0L
                        })

                let s = createdIn f (settings PermissionMode.Ask)

                f.store.Append(s.id, MessageBody.Notice "history", DateTimeOffset.UnixEpoch)
                |> ignore

                f.model.Reply(fun _ ->
                    { turn "unfinished" [] with
                        stop = StopReason.Other "content_filter"
                    })

                Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                do! settle f
                let lean = List.exactlyOne f.model.Requests
                Expect.equal lean.instructions Loop.compactionInstructions "the oversized prefix was skipped"

                rendered <- "updated before the first normal request"
                window <- 100_000L
                f.model.Reply(fun _ -> turn "answer" [])
                send f s.id "continue"
                do! settle f

                Expect.equal
                    (List.last f.model.Requests).instructions
                    rendered
                    "first normal request reads current instructions"
            }

        testCase "manual compaction refuses a spent Session or root budget before reserving a step"
        <| fun () ->
            use f = fixture id
            let root = createdIn f (settings PermissionMode.Ask)
            let child = childOf f root
            f.store.AddSpend(child.id, (turn "previous" []).usage)

            for limited in [ child.id; root.id ] do
                f.store.UpdateSession(
                    limited,
                    fun s ->
                        { s with
                            budget = Some(Usage.spent s.spent)
                        }
                )
                |> ignore

                for id in
                    (if limited = root.id then
                         [ root.id; child.id ]
                     else
                         [ child.id ]) do
                    Expect.equal (f.host.Compact id) (Error "The Session budget is spent.") "refused at admission"
                    Expect.isFalse (f.host.IsStepping id) "no step reserved"

                f.store.UpdateSession(limited, fun s -> { s with budget = None }) |> ignore

            Expect.isEmpty f.model.Requests "no provider spend"

        testCaseTask "invalid lean summaries preserve the active history and frozen instructions and count their usage"
        <| fun () ->
            task {
                for invalid in invalidTurns do
                    let mutable instructions = "frozen"

                    use f =
                        fixture (fun c ->
                            { c with
                                instructions = fun _ _ -> instructions
                            })

                    let s = createdIn f (settings PermissionMode.Ask)
                    let answer = turn "answer" []
                    f.model.Reply(fun _ -> answer)
                    send f s.id "question"
                    do! settle f
                    let history = f.store.Path s.id
                    instructions <- "changed"
                    f.model.Fail(contextLimit false)

                    let usage =
                        {
                            input = 19L
                            output = 3L
                            cacheRead = 5L
                            cacheWrite = 2L
                        }

                    f.model.Reply(fun _ -> { invalid with usage = usage })
                    Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                    do! settle f

                    let path = f.store.Path s.id
                    Expect.equal (List.take history.Length path) history "previous history stays active"

                    match List.skip history.Length path with
                    | [ { body = MessageBody.Notice reason } ] ->
                        Expect.stringStarts reason "Compaction failed: " "visible failure"
                    | other -> failtestf "Expected only a failure notice, got %O." other

                    Expect.equal f.model.Requests.Length 3 "one fallback"

                    Expect.equal
                        (f.store.Session s.id).Value.spent
                        (Usage.add answer.usage usage)
                        "invalid lean turn is charged once"

                    Expect.isEmpty (f.store.Tasks s.id) "no tool was dispatched"
                    f.model.Reply(fun _ -> answer)
                    send f s.id "continue"
                    do! settle f

                    Expect.equal
                        (List.last f.model.Requests).instructions
                        "frozen"
                        "failed compaction keeps the snapshot"
            }

        testCaseTask "reactive recovery uses the newly prepared messages after a pinned cutoff or proactive summary"
        <| fun () ->
            task {
                for proactive in [ false; true ] do
                    use f =
                        fixture (fun c ->
                            { c with
                                contextWindow = fun _ -> 1_000L
                                reservedOutput = fun _ -> 100L
                            })

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Ask with
                                tools = Set.singleton "probe"
                            }

                    let old, _, _ = seedCompaction f s.id (if proactive then 2_500 else 1_200)

                    if proactive then
                        f.model.Reply(fun _ -> turn "proactive summary" [])

                    f.model.Fail(contextLimit false)
                    f.model.Fail(contextLimit false)
                    f.model.Reply(fun _ -> turn "reactive summary" [])
                    f.model.Fail(contextLimit false)
                    send f s.id "pending input"
                    do! settle f

                    let requests = f.model.Requests

                    let failed, lean, reduced, retried =
                        match (if proactive then requests.Tail else requests) with
                        | [ failed; lean; reduced; retried ] -> failed, lean, reduced, retried
                        | rest -> failtestf "Expected four requests including one normal retry, got %d." rest.Length

                    if proactive then
                        Expect.isEmpty requests.Head.tools "proactive compaction stays lean"

                        Expect.hasLength
                            failed.messages
                            2
                            "only the proactive summary and pending input reach the normal step"

                        Expect.equal
                            failed.messages.Head.body
                            (summaryWithHistory
                                "proactive summary\n\nRecently referenced files:\n- second.fs\n- first.fs\n\nNewest completed exchange:\nUser: Inspect files\nAssistant: first observation\nAssistant: latest observation")
                            "freshly summarized history"
                    else
                        Expect.notEqual failed.messages[2] old "normal step used the new cutoff"

                    let prompt = List.last lean.messages

                    Expect.equal
                        lean.messages
                        (failed.messages @ [ prompt ])
                        "lean starts from exactly the rejected request"

                    let trimmed = Context.trimForCompaction failed.messages |> Option.get
                    Expect.equal reduced.messages (trimmed @ [ prompt ]) "reduction trims the prepared history"

                    for request in [ lean; reduced ] do
                        Expect.equal request.instructions Loop.compactionInstructions "lean summary instructions"
                        Expect.isEmpty request.tools "no tools during recovery"

                    Expect.equal retried.tools failed.tools "the single normal retry restores the offered tools"

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "The model request failed: window exceeded")
                        "a second normal failure ends recovery"
            }

        testCaseTask "reactive lean fallback can advance an older pinned cutoff before trimming"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            contextWindow = fun _ -> 1_000L
                            reservedOutput = fun _ -> 100L
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            tools = Set.empty
                        }

                let old, recent, _ = seedCompaction f s.id 1_200
                f.model.Reply(fun _ -> turn "first answer" [])
                send f s.id "continue"
                do! settle f

                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Reply(fun _ -> turn "summary" [])
                f.model.Reply(fun _ -> turn "resumed" [])
                send f s.id "next"
                do! settle f

                match f.model.Requests with
                | [ first; failed; lean; reduced; _ ] ->
                    let prompt = List.last lean.messages
                    Expect.notEqual first.messages[2] old "the first turn pinned the old cutoff"
                    Expect.equal failed.messages[2] first.messages[2] "the failed turn still had the pinned view"
                    Expect.equal failed.messages[4] recent "the later result is still verbatim"
                    Expect.equal lean.messages (failed.messages @ [ prompt ]) "the initial lean attempt keeps that view"

                    Expect.equal
                        reduced.messages
                        (Context.applyMicrocompact
                            (Some
                                {
                                    cutoff = recent.id
                                    cleared = Set.singleton recent.id
                                })
                            failed.messages
                         @ [ prompt ])
                        "the reduction clears the later result in place and keeps the tool pairs"

                    Expect.notEqual reduced.messages[4] recent "the later result is now a placeholder"

                    Expect.isTrue
                        (f.host.ContextBreakdown(s.id).Value.anchoredToReported)
                        "the unpinned reactive retry establishes trust"
                | requests -> failtestf "Expected five requests, got %d." requests.Length
            }

        testCaseTask "a started normal context failure stops without summarizing"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Fail(contextLimit true)
                send f s.id "question"
                do! settle f
                Expect.hasLength f.model.Requests 1 "only one normal request"

                Expect.equal
                    (List.last (f.Bodies s.id))
                    (MessageBody.Notice "The model request failed: window exceeded")
                    "the failure is reported"
            }

        testCaseTask "summary retries microcompact and trim while session history keeps original messages"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                let old, _, _ = seedCompaction f s.id 1_200

                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Reply(fun _ -> turn "continuation" [])
                f.model.Reply(fun _ -> turn "resumed" [])
                send f s.id "pending input"
                do! settle f

                let original, summary, lighter, trimmed, resumed =
                    match f.model.Requests with
                    | [ original; summary; lighter; trimmed; resumed ] -> original, summary, lighter, trimmed, resumed
                    | requests -> failtestf "Expected five requests, got %d." requests.Length

                let prompt = List.last summary.messages
                Expect.equal summary.messages (original.messages @ [ prompt ]) "the initial summary sees the whole path"
                Expect.equal lighter.messages.Length summary.messages.Length "the first retry clears old result text"
                Expect.notEqual lighter.messages[2] old "the old result is microcompacted for the summary"

                Expect.equal
                    trimmed.messages
                    (List.skip 5 lighter.messages)
                    "the second retry drops half and skips the orphaned result, keeping the same prompt"

                expectNoArchive f s.id

                for request in [ summary; lighter; trimmed ] do
                    Expect.isEmpty request.tools "recovery never offers tools"

                    Expect.equal
                        request.instructions
                        Loop.compactionInstructions
                        "each summary uses the structured prompt"

                Expect.equal
                    (resumed.messages |> List.map _.body)
                    [
                        summaryWithHistory
                            "continuation\n\nRecently referenced files:\n- second.fs\n- first.fs\n\nNewest completed exchange:\nUser: Inspect files\nAssistant: first observation\nAssistant: latest observation"
                        MessageBody.Input(Source.User, [ Part.Text "pending input" ])
                    ]
                    "the summary keeps recent files from trimmed history and preserves pending input"

                Expect.equal
                    (List.last (f.Bodies s.id))
                    (MessageBody.Assistant(turn "resumed" []))
                    "the model resumes work"

                let reader =
                    createdIn
                        f
                        { settings PermissionMode.Ask with
                            workspace = Workspace.Dir("/reader", WorkspaceAccess.ReadWrite)
                        }

                let sql =
                    "SELECT m.id, m.body FROM messages_fts JOIN messages m ON m.seq = messages_fts.rowid WHERE messages_fts MATCH 'work' AND m.kind = 'result'"

                let! results = historyCalls f reader.id [ sqlCall sql ]
                let rows = results |> List.exactlyOne |> historyText |> historyRows
                Expect.equal (rows.GetArrayLength()) 1 "FTS finds the pre-summary result across Sessions"
                Expect.equal (rows[0].[0].GetString()) (messageText old.id) "stored message ID"
                Expect.equal (rows[0].[1].GetString() |> nonNull |> StoreJson.decodeBody) old.body "original content"
            }

        testCaseTask "summary retries stop after two attempts to reduce context and never retry a started request"
        <| fun () ->
            task {
                for started, expected in [ false, 4; true, 1 ] do
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Ask)

                    for index in 1..8 do
                        f.store.Append(s.id, MessageBody.Notice(string index), DateTimeOffset.UnixEpoch)
                        |> ignore

                    for _ in 1..expected do
                        f.model.Fail(contextLimit started)

                    Expect.isOk (f.host.Compact s.id) "explicit compaction starts"
                    do! settle f

                    let lengths = f.model.Requests |> List.map (fun request -> request.messages.Length)

                    Expect.equal
                        lengths
                        (List.take expected [ 9; 9; 5; 3 ])
                        "only unstarted context failures shrink the path"

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "Compaction failed: window exceeded")
                        "the last failure is reported"
            }
    ]

let private historyTests =
    [
        testCaseTask "history returns one bounded inline SQL result through the host"
        <| fun () ->
            task {
                use f = fixture (fun c -> { c with inlineChars = 80 })
                let caller = createdIn f (settings PermissionMode.Ask)

                let! replies =
                    historyCalls f caller.id [ sqlCall "SELECT printf('%0500000d', 1) AS value" ]

                Expect.equal
                    (historyText replies.Head)
                    """{"columns":["value"],"rows":[],"truncated":true}"""
                    "oversized first cell"

                Expect.isFalse
                    (Directory.Exists(Path.Combine(f.store.SessionDirectory caller.id, "results")))
                    "no saved file"
            }

        testCaseTask "three history calls in one turn return their own rows"
        <| fun () ->
            task {
                use f = fixture id
                let caller = createdIn f (settings PermissionMode.Ask)
                let! replies = historyCalls f caller.id [ for n in 1..3 -> sqlCall $"SELECT %d{n}" ]

                let values =
                    replies
                    |> List.map (historyText >> historyRows >> (fun rows -> rows.[0].[0].GetInt32()))

                Expect.equal values [ 1; 2; 3 ] "one result per call in turn order"
            }
    ]

let private hookTests =
    [
        testCaseTask "Stop hooks pause completion up to three times and a tool turn resets the count"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            stop = fun _ text _ -> Task.FromResult(Error("revise " + text))
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "before tools" [])
                f.model.Reply(fun _ -> turn "" [ call "probe" "probe" "read" ])

                for n in 1..4 do
                    f.model.Reply(fun _ -> turn (string n) [])

                send f s.id "work"
                do! settle f

                let reasons =
                    f.Bodies s.id
                    |> List.choose (function
                        | MessageBody.Input(Source.System "hook:stop", [ Part.Text text ]) -> Some text
                        | _ -> None)

                Expect.equal
                    reasons
                    [ "revise before tools"; "revise 1"; "revise 2"; "revise 3" ]
                    "each block feeds another request until the cap"

                Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the fourth natural turn ends"
            }

        testCaseTask "incomplete turns store partial output without replaying or executing tool calls"
        <| fun () ->
            task {
                let calls = [ call "discard" "probe" "{}" ]

                for stop, calls, reason in
                    [
                        StopReason.OutputLimit, calls, "output limit"
                        StopReason.ContextLimit, calls, "context limit"
                        StopReason.Other "content_filter", calls, "content_filter"
                        StopReason.Natural, calls, "natural stop with tool calls"
                        StopReason.ToolUse, [], "tool use without calls"
                    ] do
                    let mutable hooks = 0

                    use f =
                        fixture (fun config ->
                            { config with
                                stop =
                                    fun _ _ _ ->
                                        hooks <- hooks + 1
                                        Task.FromResult(Ok())
                            })

                    let session = createdIn f (settings PermissionMode.Ask)

                    let partial =
                        { turn "partial answer" calls with
                            reasoning = Some "partial reasoning"
                            native = Some """{"replay":"may contain a tool call"}"""
                            stop = stop
                        }

                    f.model.Reply(fun _ -> partial)
                    send f session.id "work"
                    do! settle f
                    Expect.equal hooks 0 "incomplete turns do not run Stop hooks"
                    Expect.isEmpty (f.store.Tasks session.id) "no task was admitted"
                    Expect.equal (f.host.State session.id) (Some SessionState.Idle) "the step ends cleanly"

                    match f.Bodies session.id with
                    | [ MessageBody.Input _; MessageBody.Assistant stored; MessageBody.Notice notice ] ->
                        let expectedStop =
                            if stop = StopReason.Natural then
                                StopReason.Other "the model reported a natural stop with tool calls"
                            else
                                stop

                        Expect.equal
                            stored
                            { partial with
                                calls = []
                                native = None
                                stop = expectedStop
                            }
                            "only replay data and a contradictory natural stop change"

                        Expect.stringContains notice reason "visible incomplete-stop reason"

                        match Loop.childOutcome (Some(MessageBody.Assistant stored)) with
                        | Outcome.Failed text ->
                            Expect.stringContains text reason "child fails with the stop reason"
                            Expect.stringContains text "partial answer" "child keeps useful partial text"
                        | outcome -> failtestf "Expected failed child outcome, got %O" outcome
                    | bodies -> failtestf "Expected a partial assistant and notice, got %O" bodies

                    Expect.isTrue (Loop.completeToolHistory (f.store.Path session.id)) "the history is replayable"

                    f.model.Reply(fun request ->
                        Expect.isTrue
                            (Loop.completeToolHistory request.messages)
                            "the next model receives paired history"

                        turn "recovered" [])

                    send f session.id "retry"
                    do! settle f

                    Expect.equal
                        (List.last (f.Bodies session.id))
                        (MessageBody.Assistant(turn "recovered" []))
                        "can continue"
            }

        testCaseTask "a user message queued during a Stop hook resets the block count for its turn"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let resume =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun c ->
                        { c with
                            stop =
                                fun _ text cancellation ->
                                    task {
                                        match text with
                                        | "pause" ->
                                            entered.TrySetResult() |> ignore
                                            do! resume.Task.WaitAsync cancellation
                                            return Error "last block on the old input"
                                        | _ -> return Error "revise"
                                    }
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "first" [])
                f.model.Reply(fun _ -> turn "pause" [])

                for n in 1..4 do
                    f.model.Reply(fun _ -> turn (string n) [])

                send f s.id "initial input"
                do! entered.Task.WaitAsync within
                send f s.id "new input"
                resume.SetResult()
                do! settle f

                Expect.equal f.model.Requests.Length 6 "the new input gets its own three blocks"

                Expect.equal
                    (f.model.Requests[2].messages |> List.last |> _.body)
                    (MessageBody.Input(Source.User, [ Part.Text "new input" ]))
                    "queued input starts the next request"
            }

        testCaseTask "interrupt cancels a pending Stop hook without adding its feedback"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun c ->
                        { c with
                            stop =
                                fun _ text cancellation ->
                                    task {
                                        match text with
                                        | "wait" ->
                                            entered.TrySetResult() |> ignore
                                            do! Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                                            return Error "too late"
                                        | _ -> return Error "revise"
                                    }
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "first" [])
                f.model.Reply(fun _ -> turn "wait" [])
                send f s.id "work"
                do! entered.Task.WaitAsync within
                f.host.Interrupt s.id
                do! settle f

                Expect.equal
                    (List.last (f.Bodies s.id))
                    (MessageBody.Notice "Interrupted.")
                    "the interrupt ends the loop"

                Expect.equal f.model.Requests.Length 2 "no extra request after interruption"

                let state =
                    HostState.empty
                    |> HostState.incrementStopBlocks s.id
                    |> HostState.interrupt s.id

                Expect.equal (HostState.stopBlockCount s.id state) 0 "interrupt resets the counter"
            }
    ]

let private inlineDeadlineTest =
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
                        state = TaskState.Running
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
                                (fun _ -> Report.Inline outcome)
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

let private sendWhenIdle (f: Fixture) id text =
    f.host.SendWhenIdle(id, Source.User, [ Part.Text text ], { id = text; digest = "digest:" + text }, None, None)
    |> Result.defaultWith failtest

let private lifecycleRegressions =
    [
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
                            tool "probe" ToolKind.Read within (fun _ token ->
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

                let session = createdIn f (settings PermissionMode.Ask)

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
                Expect.isTrue (f.store.HasAttachedInput(session.id, admitted.message.id)) "durable attachment"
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
                    (f.host.State session.id
                     |> Option.exists (function
                         | SessionState.WaitingForUser _ -> true
                         | _ -> false))
                    "the turn is parked"

                Expect.isFalse (f.events |> Seq.contains doneEvent) "Waiting retains the receipt"
                Expect.isFalse (f.host.IsGroupTurnActive session.id) "waiting client receipt stays private"

                let question =
                    f.store.UnfinishedTasks session.id
                    |> List.find (fun task -> task.state = TaskState.WaitingForAnswer)

                f.host.Respond(question.id, "yes") |> Result.defaultWith failtest
                do! stopEntered.Task.WaitAsync within
                Expect.isFalse (f.events |> Seq.contains doneEvent) "Stop hook retains the receipt"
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

                let session = createdIn f (settings PermissionMode.Ask)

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
                    let session = createdIn f (settings PermissionMode.Ask)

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
                        Expect.equal question.state TaskState.WaitingForAnswer "parked"

                        f.host.Interrupt(session.id, input = unrelated)

                        Expect.equal
                            (f.store.Task question.id).Value.state
                            question.state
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
                let session = createdIn f (settings PermissionMode.Ask)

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
                let session = createdIn f (settings PermissionMode.Ask)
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
                    let! idle = f.host.WhenStepsIdle within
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
                let session = createdIn f (settings PermissionMode.Ask)

                let accept (host: Host) =
                    host.SendWhenIdle(
                        session.id,
                        Source.User,
                        [ Part.Text "persistent prompt" ],
                        { id = "print"; digest = "digest" },
                        None,
                        None
                    )
                    |> Result.defaultWith failtest

                f.host.Bind(
                    session.id,
                    fun settings ->
                        let receipt = (accept f.host).message.id
                        Expect.isTrue (f.store.HasAttachedInput(session.id, receipt)) "already attached before the step"
                        f.host.Interrupt(session.id, input = receipt)
                        Ok settings
                )
                |> Result.defaultWith failtest

                do! settle f
                Expect.isEmpty f.model.Requests "the worker was interrupted before the model"
                let receipt = (accept f.host).message.id
                f.CloseStore()
                use reopened = Store.Open f.directory
                use restarted = new Host(reopened, f.config)
                Expect.isTrue (reopened.HasAttachedInput(session.id, receipt)) "startup preserves the receipt"
                Expect.equal (accept restarted).message.id receipt "redelivery can find the original input"
            }

        testCaseTask "closing an attached Waiting receipt publishes closure before completion"
        <| fun () ->
            task {
                use f = fixture id
                let session = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"Proceed?"}""" ])
                let receipt = (sendWhenIdle f session.id "close this").message.id
                do! settle f

                Expect.isTrue
                    (f.host.State session.id
                     |> Option.exists (function
                         | SessionState.WaitingForUser _ -> true
                         | _ -> false))
                    "parked"

                f.host.Close session.id
                do! settle f
                Expect.equal (f.host.State session.id) (Some SessionState.Closed) "closed"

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
                let session = createdIn f (settings PermissionMode.Ask)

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
                    f.store.CreateTask(session.id, pending, TaskState.Pending, issued.message.id)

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
                let s = createdIn f (settings PermissionMode.Ask)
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
                let s = createdIn f (settings PermissionMode.Ask)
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

                let s = createdIn f (settings PermissionMode.Ask)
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
                onDone <- fun () -> waiter <- Some(f.host.WhenStepsIdle(TimeSpan.FromMinutes 1.))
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

                let s = createdIn f (settings PermissionMode.Ask)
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

                use f =
                    fixture (fun c ->
                        let adapter =
                            tool "run" ToolKind.External Timeout.InfiniteTimeSpan (fun _ cancellation ->
                                task {
                                    entered.SetResult()
                                    do! Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                                    return Outcome.Cancelled
                                })

                        { c with
                            toolSnapshot =
                                fun () ->
                                    { c.toolSnapshot () with
                                        adapters = [ adapter ]
                                    }
                        })

                let s = createdIn f (settings PermissionMode.Ask)

                f.model.Reply(fun _ -> turn "" [ call "approved" "run" "first"; call "waiting" "run" "second" ])

                send f s.id "two calls"
                do! settle f
                let approved = f.store.Tasks s.id |> List.find (fun t -> t.callId = "approved")
                f.host.Answer(approved.id, true) |> Result.defaultWith failtest
                do! entered.Task.WaitAsync within
                do! eventually (fun () -> not (f.host.IsStepping s.id)) "the loop parks behind the approved task"

                let! idle = f.host.WhenStepsIdle(TimeSpan.FromMilliseconds 30.)
                Expect.isFalse idle "a running approved call still counts"
                f.host.StopTask approved.id
                let! idle = f.host.WhenStepsIdle within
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
                                tool "run" ToolKind.External TimeSpan.Zero (fun _ _ ->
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
                                    fun _ scope ->
                                        if boundary = "scope" && Interlocked.Increment(&scopes) = 2 then
                                            fail boundary

                                        Ok scope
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
                                        | Event.TaskChanged { state = TaskState.WaitingForAnswer } when
                                            boundary = "prompt event"
                                            ->
                                            fail boundary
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

                let adapter =
                    { tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ cancellation ->
                          task {
                              entered.SetResult()
                              do! Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                              return Outcome.Cancelled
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

                let s = createdIn f (settings PermissionMode.Ask)

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call "question" "ask_user" """{"question":"Ready?"}"""
                            call "started" "probe" "first"
                            call "failed" "probe" "broken"
                        ])

                send f s.id "go"
                let! idle = f.host.WhenStepsIdle(TimeSpan.FromSeconds 3.)
                Expect.isTrue idle "the failing admission releases the sibling inline wait"

                let started = f.store.Tasks s.id |> List.find (fun task -> task.callId = "started")
                Expect.equal started.state TaskState.Running "the started tool still runs as background work"

                match List.skip 2 (f.Bodies s.id) with
                | [ MessageBody.Result("question", TaskReply.Finished Outcome.Cancelled)
                    MessageBody.Result("started", TaskReply.Started(id, _))
                    MessageBody.Result("failed", TaskReply.Finished(Outcome.Failed _))
                    MessageBody.Notice reason ] ->
                    Expect.equal id started.id "the original call keeps its background handle"
                    Expect.stringContains reason "broken sibling target" "the failed call is reported"
                | bodies -> failtestf "Unexpected turn settlement %O" bodies

                f.model.Reply(fun _ -> turn "reported" [])
                f.host.StopTask started.id
                do! settle f
                Expect.equal (notifications (f.Bodies s.id) |> List.map fst) [ started.id ] "the sibling reports once"
            }

        testCaseTask "a failing completion publisher still releases the inline result"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        let adapter =
                            tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ _ -> returned "worked")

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

                let s = createdIn f (settings PermissionMode.Ask)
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
                let parent = createdIn f (settings PermissionMode.Ask)
                let child = childOf f parent
                let client = { id = "send"; digest = "same" }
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
                                contextWindow = fun _ -> 1_000L
                                reservedOutput = fun _ -> 100L
                            })

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Ask with
                                tools = Set.empty
                            }

                    seedCompaction f s.id 2_500 |> ignore

                    if interrupt then
                        f.model.Block()
                    else
                        f.model.Fail
                            {
                                kind = ProviderErrorKind.Other
                                message = "summary failed"
                                started = false
                                retryAfter = None
                            }

                    send f s.id "pending question"

                    if interrupt then
                        do! eventually (fun () -> f.model.Requests.Length = 1) "full compaction is running"
                        f.host.Interrupt s.id

                    do! settle f
                    let current, path = (f.store.Session s.id).Value, f.store.Path s.id
                    let expected = Context.estimateInput None 0 [] path

                    Expect.equal
                        (f.host.EstimateContext(current, path))
                        expected
                        "the original result remains in the view"
            }

        testCaseTask "same-name saves in one invocation return distinct files and retain their bytes"
        <| fun () ->
            task {
                let adapter =
                    { tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ _ -> returned "") with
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

                let s = createdIn f (settings PermissionMode.Ask)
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
                    tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ cancellation ->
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

                let s = createdIn f (settings PermissionMode.Ask)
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
                                fun _ _ ->
                                    entered.SetResult()
                                    release.Task.WaitAsync(within).GetAwaiter().GetResult()
                                    "instructions"
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                let other = createdIn f (settings PermissionMode.Ask)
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

let private yieldTests =
    let park =
        { tool "probe" ToolKind.Harness within (fun _ _ -> returned "posted") with
            run =
                fun context _ _ ->
                    context.yieldTurn ()
                    returned "posted" |> ToolResult.fromTask
        }

    let failed =
        tool "slow" ToolKind.Read within (fun _ _ -> Task.FromResult(Outcome.Failed "sibling failed"))

    let run = tool "run" ToolKind.External within (fun _ _ -> returned "approved")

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

                    let s = createdIn f (settings PermissionMode.Ask)

                    f.model.Reply(fun _ ->
                        { turn "" [ call "park" "probe" "{}" ] with
                            parts = []
                        })

                    send f s.id "coordinate"

                    do! settle f
                    Expect.hasLength f.model.Requests 1 "yield does not call the model again"
                    Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the Session is idle"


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

                    let s = createdIn f (settings PermissionMode.Ask)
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
                    let read = tool "slow" ToolKind.Read within (fun _ _ -> returned "read")

                    use f =
                        fixture (fun c ->
                            { c with
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ read; park ]
                                        }
                            })

                    let s = createdIn f (settings PermissionMode.Ask)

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

                    let s = createdIn f (settings PermissionMode.Ask)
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

                        let s = createdIn f (settings PermissionMode.Ask)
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

                        let s = createdIn f (settings PermissionMode.Ask)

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
                                (TaskState.WaitingForPermission(Some "/work"))
                                "approval is pending"

                            f.host.Answer(waiting.id, true) |> Result.defaultWith failtest
                        else
                            Expect.equal waiting.state TaskState.WaitingForAnswer "the question is pending"
                            f.host.Respond(waiting.id, "approved") |> Result.defaultWith failtest

                        do! settle f
                        Expect.hasLength f.model.Requests 1 "settlement yields without a second model request"
                        Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the Session becomes idle"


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



let private retirementTests =
    testCaseTask "retired adapters drain while suspended, approved, and running in the background"
    <| fun () ->
        task {
            for waiting in [ true; false ] do
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let release =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let adapter =
                    { tool "run" ToolKind.External TimeSpan.Zero (fun _ cancellation ->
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
                        PermissionMode.Ask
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

                    let! idle = f.host.WhenStepsIdle within
                    Expect.isTrue idle "the tool no longer has an active model step"

                let drained =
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

let private rootBudgetTests =
    [
        for budgetedAtStart, setWhileRunning, expected in [ true, false, 120L; false, false, 240L; false, true, 120L ] do
            let title =
                if budgetedAtStart then
                    "an exhausted root budget stops a waiting child before its provider call"
                elif setWhileRunning then
                    "setting a root budget fences subsequent child provider admissions"
                else
                    "unbudgeted siblings reach the provider concurrently"

            testCaseTask title
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f (settings PermissionMode.Ask)

                    let setBudget () = f.host.SetBudget(root.id, Some 100L)

                    if budgetedAtStart then
                        setBudget ()

                    let first = childOf f root
                    let second = childOf f root

                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let alsoEntered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let reply =
                        { turn "finished" [] with
                            usage = { Usage.zero with input = 120L }
                        }

                    f.model.ReplyAsync(fun _ token ->
                        task {
                            entered.SetResult()
                            do! f.release.Task.WaitAsync token
                            return reply
                        })

                    f.model.ReplyAsync(fun _ _ ->
                        alsoEntered.SetResult()
                        Task.FromResult reply)

                    send f first.id "first"
                    do! entered.Task.WaitAsync within

                    if setWhileRunning then
                        setBudget ()

                    send f second.id "second"

                    try
                        if expected = 240L then
                            do! alsoEntered.Task.WaitAsync within
                        else
                            do! eventually (fun () -> (f.store.Head second.id).IsSome) "the sibling attached input"
                    finally
                        f.release.TrySetResult() |> ignore

                    do! settle f
                    Expect.equal (Usage.spent (f.store.Session root.id).Value.spent) expected "root accounting"

                    let childRequests =
                        f.model.Requests
                        |> List.filter (fun request ->
                            request.messages
                            |> List.exists (fun message -> message.session = first.id || message.session = second.id))

                    Expect.hasLength childRequests (if expected = 120L then 1 else 2) "child provider admissions"

                    if expected = 120L then
                        match (f.store.Head second.id).Value.body with
                        | MessageBody.Notice reason ->
                            Expect.stringContains reason "budget is spent" "the sibling stops visibly"
                        | other -> failtestf "expected a budget notice, got %O" other
                }

        testCaseTask "a timed out classifier holds the root budget until its physical usage is recorded"
        <| fun () ->
            task {
                let started =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let physical =
                    TaskCompletionSource<Result<Verdict * Usage, string>>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    )

                use f =
                    fixture (fun config ->
                        { config with
                            classifier =
                                Some(fun _ _ ->
                                    started.TrySetResult() |> ignore
                                    physical.Task)
                            classifierTimeout = TimeSpan.FromMilliseconds 100.
                        })

                let root = createdIn f (settings PermissionMode.Auto)
                f.host.SetBudget(root.id, Some 200L)
                let child = childOf f root
                f.model.Reply(fun _ -> turn "" [ call "guarded" "run" "make" ])
                send f root.id "build"

                try
                    do! started.Task.WaitAsync within

                    do!
                        eventually
                            (fun () ->
                                f.store.Tasks root.id
                                |> List.exists (fun task -> TaskState.isWaiting task.state))
                            "the logical classifier timeout opens human approval"

                    send f child.id "next charge"
                    do! eventually (fun () -> (f.store.Head child.id).IsSome) "the child attached its input"
                    Expect.hasLength f.model.Requests 1 "the classifier still owns the root admission"
                finally
                    physical.TrySetResult(Ok(Verdict.Allow, { Usage.zero with input = 120L }))
                    |> ignore

                do! settle f
                Expect.hasLength f.model.Requests 1 "late physical usage exhausted the root before the child could call"
                Expect.equal (Usage.spent (f.store.Session root.id).Value.spent) 230L "late usage is recorded once"

                Expect.isTrue
                    ((f.store.Tasks root.id)
                     |> List.exists (fun task -> TaskState.isWaiting task.state))
                    "late verdict leaves the human prompt in place"
            }
    ]

let private todoTests =
    let selected mode =
        let baseSettings = settings mode

        { baseSettings with
            tools = Set.add "todo" baseSettings.tools
        }

    let item title status : TodoItem = { title = title; status = status }

    let arguments (items: TodoItem list) =
        items
        |> List.map (fun item -> item.title, TodoStatus.key item.status)
        |> JsonOutput.todoArguments

    let active (f: Fixture) session =
        (f.store.ObserveActive(session).Value |> fst).todos

    let waitSteps (f: Fixture) =
        task {
            let! idle = f.host.WhenStepsIdle within
            Expect.isTrue idle "all current inline steps settled"
        }

    [
        testCase "tool input enforces exact keys, title bytes, statuses and array size"
        <| fun () ->
            let title = String('界', 66) + "ab"
            let items = [ for _ in 1..12 -> item title TodoStatus.InProgress ]

            for valid in [ []; items ] do
                Expect.equal
                    (HostBuiltIns.todo (arguments valid))
                    (Outcome.Returned [ Part.TodoList valid ])
                    "valid list is preserved in order"

            for invalid in
                [
                    arguments (item "13" TodoStatus.Done :: items)
                    for title in [ String('界', 67); "  "; "a\nb"; "a\rb"; "\tname"; "x\u0000"; "x\u2028" ] do
                        arguments [ item title TodoStatus.Pending ]
                    """{"items":[],"items":[]}"""
                    """{"items":[],"extra":true}"""
                    """{"items":[{"title":"a","title":"b","status":"done"}]}"""
                    """{"items":[{"title":"a","title":"b"}]}"""
                    """{"items":[{"title":"a","status":"done","extra":true}]}"""
                    """{"items":[{"title":"a","status":"unknown"}]}"""
                    """{"items":[{"title":"a","status":true}]}"""
                    """{"items":null}"""
                    """{"items":[null]}"""
                    """{"\uD800":[]}"""
                    """{"\uDC00":[]}"""
                    """{"items":[{"\uD800":"x","status":"done"}]}"""
                    """{"items":[{"title":"\uD800","status":"done"}]}"""
                    "[]"
                ] do
                match HostBuiltIns.todo invalid with
                | Outcome.Failed _ -> ()
                | other -> failtestf "Invalid todo returned %O for %s." other invalid

        for mode in
            [
                PermissionMode.Auto
                PermissionMode.Ask
                PermissionMode.Plan
                PermissionMode.Bypass
            ] do
            testCaseTask $"todo is inline and allowed by default in {mode}"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (selected mode)
                    let list = [ item "One" TodoStatus.InProgress; item "Two" TodoStatus.Pending ]

                    f.model.Reply(fun request ->
                        Expect.exists request.tools (fun tool -> tool.name = "todo") "tool is offered"
                        turn "" [ call "set" "todo" (arguments list) ])

                    f.model.Reply(fun _ -> turn "finished" [])
                    send f s.id "start"
                    do! settle f
                    Expect.equal (active f s.id) (Some list) "the list was committed"

                    Expect.isTrue
                        (hasResult
                            "set"
                            ((=) (TaskReply.Finished(Outcome.Returned [ Part.TodoList list ])))
                            (f.Bodies s.id))
                        "result is inline"

                    let task = f.store.Tasks s.id |> List.exactlyOne

                    Expect.equal
                        task.state
                        (TaskState.Done(Outcome.Returned [ Part.Text "Todo list updated." ]))
                        "the task stores its confirmation"

                    Expect.isEmpty (notifications (f.Bodies s.id)) "no background report"
                }

            testCaseTask $"todo honors explicit ask and deny rules in {mode}"
            <| fun () ->
                task {
                    let rule = { tool = "todo"; pattern = None }

                    let mutable rules =
                        { Permissions.empty with
                            ask = [ rule ]
                        }

                    use f = fixture (fun config -> { config with rules = fun () -> rules })
                    let s = createdIn f (selected mode)
                    let list = [ item "Approved" TodoStatus.Done ]
                    f.model.Reply(fun _ -> turn "" [ call "review" "todo" (arguments list) ])
                    send f s.id "review"
                    do! waitSteps f
                    let pending = f.store.Tasks s.id |> List.exactlyOne

                    Expect.equal
                        pending.state
                        (TaskState.WaitingForPermission(Some "/work"))
                        "explicit ask parks the task"

                    Expect.isNone (active f s.id) "list stays empty until approval"
                    f.model.Reply(fun _ -> turn "finished" [])
                    Expect.isOk (f.host.Answer(pending.id, true)) "approve"
                    do! settle f
                    Expect.equal (active f s.id) (Some list) "approved update committed"
                    rules <- { rules with deny = [ rule ] }
                    f.model.Reply(fun _ -> turn "" [ call "deny" "todo" (arguments []) ])
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f s.id "try again"
                    do! settle f

                    let denied =
                        function
                        | TaskReply.Finished(Outcome.Denied _) -> true
                        | _ -> false

                    Expect.isTrue (hasResult "deny" denied (f.Bodies s.id)) "deny takes precedence"
                    Expect.equal (active f s.id) (Some list) "denied clear leaves the checklist intact"
                }

        testCaseTask "approving todo with a malformed property name settles the turn with a failed result"
        <| fun () ->
            task {
                let rules =
                    { Permissions.empty with
                        ask = [ { tool = "todo"; pattern = None } ]
                    }

                use f = fixture (fun config -> { config with rules = fun () -> rules })
                let s = createdIn f (selected PermissionMode.Ask)
                let callId = "malformed"
                f.model.Reply(fun _ -> turn "" [ call callId "todo" """{"\uD800":[]}""" ])
                send f s.id "review"
                do! waitSteps f

                let pending = f.store.Tasks s.id |> List.exactlyOne
                Expect.equal pending.state (TaskState.WaitingForPermission(Some "/work")) "explicit ask parks the task"
                f.model.Reply(fun _ -> turn "finished" [])
                Expect.isOk (f.host.Answer(pending.id, true)) "approve"
                do! settle f

                let finished = f.store.Tasks s.id |> List.exactlyOne

                match finished.state with
                | TaskState.Done(Outcome.Failed reason) ->
                    let reply = TaskReply.Finished(Outcome.Failed reason)
                    Expect.isTrue (hasResult callId ((=) reply) (f.Bodies s.id)) "the failed result is attached"
                | state -> failtestf "Expected a failed todo task, got %O" state

                Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the turn is no longer suspended"
                Expect.isNone (active f s.id) "the checklist was not changed"
            }

        testCaseTask "todo commits inline with a full leaf pool and rejects mixed invalid lists atomically"
        <| fun () ->
            task {
                let poolFull =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun config ->
                        let busy =
                            tool "probe" ToolKind.Read TimeSpan.Zero (fun _ cancellation ->
                                task {
                                    poolFull.SetResult()
                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                    return Outcome.Cancelled
                                })

                        { config with
                            maxTasks = 1
                            toolSnapshot =
                                fun () ->
                                    { config.toolSnapshot () with
                                        adapters = [ busy ]
                                    }
                        })

                let s = createdIn f (selected PermissionMode.Ask)
                let list = [ item "Keep" TodoStatus.InProgress ]
                f.model.Reply(fun _ -> turn "" [ call "leaf" "probe" "{}" ])
                f.model.Reply(fun _ -> turn "slot held" [])
                send f s.id "hold slot"
                do! poolFull.Task.WaitAsync within
                do! waitSteps f
                f.model.Reply(fun _ -> turn "" [ call "set" "todo" (arguments list) ])

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call
                                "invalid"
                                "todo"
                                """{"items":[{"title":"A","status":"done"},{"title":" ","status":"pending"}]}"""
                        ])

                f.model.Reply(fun _ -> turn "finished" [])
                send f s.id "track it"
                do! waitSteps f
                Expect.equal (active f s.id) (Some list) "the invalid list leaves the previous one intact"

                let invalid =
                    function
                    | TaskReply.Finished(Outcome.Failed _) -> true
                    | _ -> false

                Expect.isTrue (hasResult "invalid" invalid (f.Bodies s.id)) "invalid result is completed inline"

                Expect.equal
                    (f.store.Tasks s.id |> List.find (fun task -> task.callId = "leaf")).state
                    TaskState.Running
                    "slot still occupied"

                Expect.equal f.model.Requests.Length 5 "the model continued without releasing a slot"
            }

        testCaseTask "todo keeps the exact prefix across updates and survives repeated full compactions"
        <| fun () ->
            task {
                let mutable instructions = "original instructions"

                use f =
                    fixture (fun config ->
                        { config with
                            instructions = fun _ _ -> instructions
                        })

                let s = createdIn f (selected PermissionMode.Ask)
                let list = [ item "First" TodoStatus.Done; item "Second" TodoStatus.InProgress ]

                let compact () =
                    task {
                        f.model.Reply(fun _ -> turn "continuation" [])
                        Expect.isOk (f.host.Compact s.id) "compaction starts"
                        do! settle f

                        match (f.store.Path s.id).Head.body with
                        | MessageBody.Summary value -> return value
                        | other -> return failtestf "Expected a Summary, got %O." other
                    }

                f.model.Reply(fun _ -> turn "initial response" [])
                send f s.id "start"
                do! settle f
                let! before = compact ()
                Expect.isFalse (before.Contains "Current todo list") "an unused checklist is omitted"

                f.model.Reply(fun _ -> turn "" [ call "first" "todo" (arguments [ item "First" TodoStatus.Pending ]) ])

                f.model.Reply(fun _ ->
                    instructions <- "later workspace instructions"
                    turn "" [ call "second" "todo" (arguments list) ])

                f.model.Reply(fun _ -> turn "updated" [])
                send f s.id "track it"
                do! settle f

                for request in List.skip 2 f.model.Requests do
                    Expect.equal
                        request.instructions
                        "original instructions"
                        "updates keep the frozen prefix byte for byte"

                let! first = compact ()
                let! second = compact ()

                let json =
                    """[{"status":"done","title":"First"},{"status":"in_progress","title":"Second"}]"""

                for summary in [ first; second ] do
                    Expect.stringContains
                        summary
                        ("Current todo list:\n" + json)
                        "deterministic JSON in the continuation"

                Expect.equal (active f s.id) (Some list) "compaction leaves the active checklist unchanged"

                f.model.Reply(fun _ -> turn "" [ call "clear" "todo" (arguments []) ])
                f.model.Reply(fun _ -> turn "cleared" [])
                send f s.id "clear it"
                do! settle f
                let! cleared = compact ()
                Expect.stringContains cleared "Current todo list:\n[]" "a clear is retained explicitly"
                Expect.equal (active f s.id) (Some []) "explicit clear remains available internally"
            }

        testCaseTask "child todo starts empty and respects both tool intersections"
        <| fun () ->
            task {
                for parentOffers, delegateOffers in [ true, true; false, true; true, false ] do
                    use f = fixture id

                    let root =
                        createdIn
                            f
                            (if parentOffers then
                                 selected PermissionMode.Ask
                             else
                                 settings PermissionMode.Ask)

                    let parentItems = [ item "Parent" TodoStatus.InProgress ]

                    if parentOffers then
                        f.model.Reply(fun _ -> turn "" [ call "parent" "todo" (arguments parentItems) ])
                        f.model.Reply(fun _ -> turn "parent ready" [])
                        send f root.id "parent list"
                        do! settle f

                    let childItems = [ item "Child" TodoStatus.Done ]
                    let expected = parentOffers && delegateOffers
                    let tools = if delegateOffers then [ "todo" ] else [ "probe" ]

                    f.model.Reply(fun _ ->
                        turn
                            ""
                            [
                                call
                                    "delegate"
                                    "agent_spawn"
                                    (J.objectText [ "prompt", J.text "delegated"; "tools", J.items J.text tools ])
                            ])

                    let reply (request: ModelRequest) =
                        match request.messages.Head.body, (List.last request.messages).body with
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _),
                          MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) ->
                            let child = f.store.DirectChildren root.id |> List.exactlyOne
                            Expect.isNone (active f child.id) "child does not inherit the parent's checklist"

                            Expect.equal
                                (request.tools |> List.exists (fun tool -> tool.name = "todo"))
                                expected
                                "offered tools respect both intersections"

                            turn "" [ call "child" "todo" (arguments childItems) ]
                        | _ -> turn "finished" []

                    for _ in 1..4 do
                        f.model.Reply reply

                    send f root.id "delegate"
                    do! settle f
                    let child = f.store.DirectChildren root.id |> List.exactlyOne

                    Expect.equal
                        (active f child.id)
                        (if expected then Some childItems else None)
                        "child owns only its own permitted update"

                    Expect.equal
                        (active f root.id)
                        (if parentOffers then Some parentItems else None)
                        "child cannot update the parent"
            }
    ]

let private delegationPolicyTests =
    testList
        "delegation policy/unit"
        [
            testCase "agent_spawn distinguishes inherited, cleared and explicit reasoning effort"
            <| fun () ->
                use f = fixture id

                let parent =
                    { settings PermissionMode.Bypass with
                        effort = Some "high"
                    }

                let parse = HostTools.agentArguments parent

                for arguments, expected in
                    [
                        """{"prompt":"go"}""", Some "high"
                        """{"prompt":"go","reasoning_effort":null}""", None
                        """{"prompt":"go","reasoning_effort":"low"}""", Some "low"
                    ] do
                    let child =
                        parse arguments
                        |> Result.bind f.config.resolveSpawn
                        |> Result.defaultWith failtest

                    Expect.equal child.effort expected arguments

                for value in [ "\"\""; "\" \""; "\"x\\u0000y\""; "1"; "true"; "{}"; "[]" ] do
                    Expect.isError (parse ($"""{{"prompt":"go","reasoning_effort":%s{value}}}""")) value

            testCase "default model binding applies provider, model and three-state effort"
            <| fun () ->
                use f = fixture id

                let current =
                    { settings PermissionMode.Bypass with
                        providerProfile = Some "original"
                        effort = Some "high"
                    }

                let resolve provider model effort =
                    f.config.resolveBindModel
                        current
                        {
                            provider = provider
                            model = model
                            effort = effort
                        }

                Expect.equal (resolve None None None) (Ok current) "omitted fields preserve the settings"

                Expect.equal
                    (resolve (Some "other") (Some "new-model") (Some None))
                    (Ok
                        { current with
                            providerProfile = Some "other"
                            model = "new-model"
                            effort = None
                        })
                    "explicit provider and model replace the originals while null clears effort"

                Expect.equal
                    (resolve None None (Some(Some "low")))
                    (Ok { current with effort = Some "low" })
                    "an explicit tier replaces the previous effort"

            testCaseTask "child web fetch follows tool intersections and URL permissions"
            <| fun () ->
                task {
                    let url = "https://example.com/result"

                    let web =
                        { tool "web_fetch" ToolKind.Read (TimeSpan.FromSeconds 5.) (fun _ _ -> returned "page body") with
                            target = fun _ _ -> Ok(Target.Url url)
                        }

                    let rule =
                        {
                            tool = "web_fetch"
                            pattern = Some url
                        }

                    let allowed = Outcome.Returned [ Part.Text "page body" ]
                    let unselected = Outcome.Denied "This tool is not selected for the Session."

                    for writable in [ false; true ] do
                        for parentSelects, filter, mode, rules, expected in
                            [
                                true, None, PermissionMode.Ask, Permissions.empty, allowed
                                true,
                                Some [ "web_fetch" ],
                                PermissionMode.Ask,
                                { Permissions.empty with
                                    allow = [ rule ]
                                },
                                allowed
                                true, None, PermissionMode.Auto, Permissions.empty, allowed
                                true,
                                None,
                                PermissionMode.Ask,
                                { Permissions.empty with
                                    deny = [ rule ]
                                },
                                Outcome.Denied "A deny rule blocks web_fetch."
                                false, Some [ "web_fetch" ], PermissionMode.Ask, Permissions.empty, unselected
                                true, Some [ "probe" ], PermissionMode.Ask, Permissions.empty, unselected
                            ] do
                            let classified = ConcurrentQueue<Target>()

                            use f =
                                fixtureWithStore (fun store config ->
                                    { config with
                                        acquireWorktree = acquireWorktree store
                                        toolSnapshot =
                                            fun () ->
                                                { config.toolSnapshot () with
                                                    adapters = [ web ]
                                                }
                                        rules = fun () -> rules
                                        classifier =
                                            Some(fun request _ ->
                                                classified.Enqueue request.subject.target
                                                Task.FromResult(Ok(Verdict.Allow, Usage.zero)))
                                    })

                            let parentSettings = settings mode

                            let root =
                                createdIn
                                    f
                                    (if parentSelects then
                                         { parentSettings with
                                             tools = parentSettings.tools.Add "web_fetch"
                                         }
                                     else
                                         parentSettings)

                            let parameters =
                                [
                                    yield "prompt", J.text "fetch page"
                                    if writable then
                                        yield "workspace", J.text "worktree"
                                    for names in Option.toList filter do
                                        yield "tools", J.items J.text names
                                ]
                                |> J.objectText

                            f.model.Reply(fun _ -> turn "" [ call "spawn" "agent_spawn" parameters ])

                            let isFetchRequest (request: ModelRequest) =
                                match (List.last request.messages).body with
                                | MessageBody.Input(Source.Peer(PeerOrigin.Session _), [ Part.Text "fetch page" ]) ->
                                    true
                                | _ -> false

                            for _ in 1..5 do
                                f.model.Reply(fun request ->
                                    if isFetchRequest request then
                                        turn "" [ call "fetch" "web_fetch" (J.objectText [ "url", J.text url ]) ]
                                    else
                                        turn "finished" [])

                            send f root.id "delegate"

                            let requiresApproval =
                                expected = allowed && mode = PermissionMode.Ask && rules.allow.IsEmpty

                            if requiresApproval then
                                do!
                                    eventually
                                        (fun () ->
                                            f.events
                                            |> Seq.exists (function
                                                | Event.PermissionRequested _ -> true
                                                | _ -> false))
                                        "the child requested approval"
                            else
                                do! settle f

                            let child = f.store.DirectChildren root.id |> List.exactlyOne
                            let request = f.model.Requests |> List.find isFetchRequest

                            Expect.equal
                                (Workspace.isWritable child.settings.workspace)
                                writable
                                "the intended child scope is used"

                            for name in [ "agent_spawn"; "agent_send"; "agent_manage" ] do
                                Expect.isFalse (child.settings.tools.Contains name) "new children omit delegation tools"

                            for selected in
                                [
                                    child.settings.tools.Contains "web_fetch"
                                    request.tools |> List.exists (fun spec -> spec.name = "web_fetch")
                                ] do
                                Expect.equal selected (expected <> unselected) "both tool intersections apply"

                            let fetch = f.store.Tasks child.id |> List.exactlyOne

                            let prompts =
                                f.events
                                |> Seq.choose (function
                                    | Event.PermissionRequested prompt -> Some prompt.id
                                    | _ -> None)
                                |> List.ofSeq

                            if requiresApproval then
                                Expect.equal
                                    fetch.state
                                    (TaskState.WaitingForPermission child.settings.directory)
                                    "the child fetch is parked"

                                Expect.equal prompts [ fetch.id ] "the child approval reaches the host client"
                                Expect.isOk (f.host.Answer(fetch.id, true)) "the child fetch can be approved"
                                do! settle f
                            else
                                Expect.isEmpty prompts "the call settles without a prompt"

                            let reviewed =
                                if mode = PermissionMode.Auto then
                                    [ Target.Url url ]
                                else
                                    []

                            Expect.equal (List.ofSeq classified) reviewed "Auto reviews the child URL"

                            Expect.equal
                                (f.store.Task fetch.id).Value.state
                                (TaskState.Done expected)
                                "the permission outcome is returned"
                }

            testCaseTask "children cannot select or call private delegation tools"
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f (settings PermissionMode.Bypass)
                    let child = childOf f root

                    let calls =
                        [
                            call "spawn" "agent_spawn" """{"prompt":"work"}"""
                            call "manage" "agent_manage" """{"session":"unused","action":"close"}"""
                            call "send" "agent_send" """{"session":"unused","message":"work"}"""
                        ]

                    f.model.Reply(fun _ -> turn "" calls)
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f child.id "delegate"
                    do! settle f

                    for attempt in calls do
                        Expect.contains (f.host.UnavailableBuiltInTools(child)) attempt.name "unavailable to a child"

                        Expect.isFalse (child.settings.tools.Contains attempt.name) "child settings exclude delegation"

                        Expect.isFalse
                            (f.model.Requests.Head.tools
                             |> List.exists (fun spec -> spec.name = attempt.name))
                            "the model cannot see the tool"

                        let record =
                            f.store.Tasks child.id |> List.find (fun record -> record.callId = attempt.id)

                        Expect.equal
                            record.state
                            (TaskState.Done(Outcome.Denied "Only a Root Session can delegate to children."))
                            "a direct call is denied to a child"

                    Expect.isEmpty (f.store.DirectChildren child.id) "no grandchild was created"
                }
        ]

let private observationTests =
    testList
        "session observation/unit"
        [
            testCase "oversized first user parts are returned verbatim and read again on demand"
            <| fun () ->
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                let now = DateTimeOffset.UtcNow
                let parts = [ Part.Text(String('界', 600)); Part.Text(String('a', 600)) ]
                let input = f.store.Append(s.id, MessageBody.Input(Source.User, parts), now).message
                let tip = f.store.Append(s.id, MessageBody.Notice "head", now).message
                let expected = expectObservation f s.id "cold observation retains the exact summary"

                withUnreadableBody f tip (fun () ->
                    let observed = f.host.ObserveSession(s.id).Value
                    Expect.equal observed.summary.firstUserParts (Some parts) "the preview is returned verbatim"
                    Expect.equal observed.estimatedTokens expected "an uncached preview does not reload the path")

                withUnreadableBody f input (fun () ->
                    Expect.throws
                        (fun () -> f.host.ObserveSession(s.id) |> ignore)
                        "the oversized preview must be read from SQLite again")

                Expect.equal f.host.CachedObservationCount 1 "the token costs stay cached"

            testCaseTask "a cold observation cannot repopulate the cache after a rewind or close"
            <| fun () ->
                task {
                    for close in [ false; true ] do
                        let rendering =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        use resume = new ManualResetEventSlim(false)

                        use f =
                            fixture (fun config ->
                                { config with
                                    instructions =
                                        fun _ _ ->
                                            rendering.TrySetResult() |> ignore
                                            Expect.isTrue (resume.Wait within) "the observation was released"
                                            "live prefix"
                                })

                        let s = createdIn f (settings PermissionMode.Ask)

                        let head =
                            f.store.Append(s.id, MessageBody.Notice "committed", DateTimeOffset.UtcNow).message.id

                        let observing =
                            Task.Run(fun () -> f.host.ObserveSession(s.id, liveInstructions = true))

                        try
                            do! rendering.Task.WaitAsync within

                            let invalidate =
                                Task.Run(fun () ->
                                    Expect.equal f.host.CachedObservationCount 0 "the cold rebuild is still in flight"

                                    if close then
                                        f.host.Close s.id
                                    else
                                        Expect.isOk (f.host.Rewind(s.id, Some head)) "rewind can clear the same head")

                            do! invalidate.WaitAsync within
                        finally
                            resume.Set()

                        let! observed = observing.WaitAsync within
                        Expect.equal observed.Value.summary.session.head (Some head) "the captured snapshot is returned"
                        Expect.equal f.host.CachedObservationCount 0 "invalidation prevents publishing the capture"

                        Expect.isSome (f.host.ObserveSession s.id) "a fresh observation can still run"

                        Expect.equal
                            f.host.CachedObservationCount
                            (if close then 0 else 1)
                            "only an open Session caches"
                }

            testCase "same-head observation uses cached queued input for tokens and the preview"
            <| fun () ->
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                let now = DateTimeOffset.UtcNow
                let head = f.store.Append(s.id, MessageBody.Notice "committed", now).message
                let parts = [ Part.Text "queued input" ]

                let queued =
                    (f.store.Queue(s.id, MessageBody.Input(Source.User, parts), now)
                     |> Result.defaultWith failtest)
                        .message

                let expected =
                    expectObservation f s.id "the estimate matches the legacy active path"

                withUnreadableBody f head (fun () ->
                    withUnreadableBody f queued (fun () ->
                        let observed = f.host.ObserveSession(s.id).Value
                        Expect.equal observed.estimatedTokens expected "warm observation reuses both message costs"

                        Expect.equal
                            observed.summary.firstUserParts
                            (Some parts)
                            "warm observation reuses the queued preview"))

            testCase "same-head task observation and appends only decode new messages"
            <| fun () ->
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                let issued = call "inspect" "probe" "{}"
                let now = DateTimeOffset.UtcNow

                let input =
                    f.store.Append(s.id, MessageBody.Input(Source.User, [ Part.Text "preview" ]), now).message

                let prefix =
                    f.store.Append(s.id, MessageBody.Assistant(turn "working" [ issued ]), now).message

                let queuedBody =
                    MessageBody.Input(Source.System "fixture", [ Part.Text "queued input" ])

                let queued =
                    (f.store.Queue(s.id, queuedBody, now) |> Result.defaultWith failtest).message

                let before = expectObservation f s.id "initial observation includes queued input"

                withUnreadableBody f input (fun () ->
                    withUnreadableBody f queued (fun () ->
                        let pending =
                            f.store.CreateTask(s.id, issued, TaskState.WaitingForPermission(Some "/work"), prefix.id)

                        let sameHead = f.host.ObserveSession(s.id).Value
                        Expect.equal sameHead.summary.session.head (Some prefix.id) "the committed head stays put"

                        Expect.equal
                            sameHead.summary.firstUserParts
                            (Some [ Part.Text "preview" ])
                            "cached preview metadata is reused"

                        Expect.equal sameHead.summary.unfinishedTasks [ pending ] "unfinished tasks are refreshed"
                        Expect.equal sameHead.estimatedTokens before "the attached and queued costs are reused"

                        let notice = f.store.Append(s.id, MessageBody.Notice "new suffix", now).message
                        let advanced = f.host.ObserveSession(s.id).Value
                        Expect.equal advanced.summary.session.head (Some notice.id) "the new head is visible"

                        Expect.equal
                            advanced.estimatedTokens
                            (before + Context.messageTokens notice)
                            "only the appended suffix contributes a new cost"))

                expectObservation f s.id "the incremental result matches the full path"
                |> ignore

            testCase "batch attachment, isolated receipts, summaries and disconnected branches match the full path"
            <| fun () ->
                use f = fixture id
                let s = createdIn f (settings PermissionMode.Ask)
                let now = DateTimeOffset.UtcNow

                let input text =
                    MessageBody.Input(Source.User, [ Part.Text text ])

                let first = f.store.Append(s.id, input "original", now).message

                let oldTip =
                    f.store.Append(s.id, MessageBody.Notice "the original branch", now).message

                let baseline = expectObservation f s.id "cold start"

                for text in [ "ordinary 1"; "ordinary 2" ] do
                    f.store.Queue(s.id, input text, now) |> Result.defaultWith failtest |> ignore

                let withQueue = expectObservation f s.id "two ordinary queued inputs"
                Expect.isGreaterThan withQueue baseline "queued=1 contributes context"
                Expect.hasLength (f.store.AttachQueued s.id) 2 "ordinary attachment is a batch"
                Expect.equal (expectObservation f s.id "ordinary batch attached") withQueue "inputs count once"

                let attached =
                    f.store.Append(
                        s.id,
                        MessageBody.Input(Source.Peer(PeerOrigin.Group(GroupId "group")), [ Part.Text "group input" ]),
                        now
                    )

                let withGroup = expectObservation f s.id "group receipt attached"
                Expect.equal withGroup (withQueue + Context.messageTokens attached.message) "group input counts once"

                f.store.AppendSummary(s.id, Some attached.message.id, "condensed", [ attached.message ], now)
                |> ignore

                let compacted =
                    expectObservation f s.id "summary and trailing copy replace the cached prefix"

                Expect.isLessThan compacted withGroup "Summary stops the token walk even after the cached head"

                Expect.isOk (f.host.Rewind(s.id, Some first.id)) "rewind to the earlier input"
                expectObservation f s.id "rewind clears the cached prefix" |> ignore
                f.store.Append(s.id, input "branch input", now) |> ignore
                expectObservation f s.id "append on the new branch" |> ignore
                f.store.MoveHead(s.id, Some oldTip.id)

                Expect.equal
                    (expectObservation f s.id "head changes to a disconnected branch")
                    baseline
                    "the abandoned suffix contributes no cost"

            testCase "observations retain a child preview through appends and rewinds"
            <| fun () ->
                use f = fixture id
                let root = createdIn f (settings PermissionMode.Ask)
                let now = DateTimeOffset.UtcNow
                let origin = f.store.Append(root.id, MessageBody.Notice "delegate", now).message.id

                let child =
                    f.store.CreateAgentSession(
                        root.settings,
                        root.id,
                        origin,
                        "original request",
                        now,
                        SpawnContext.Fresh
                    )
                    |> Result.defaultWith failtest

                let prompt = f.store.AttachQueued child.id |> List.exactlyOne
                let expected = Some [ Part.Text "original request" ]

                Expect.equal
                    (f.host.ObserveSession(child.id).Value.summary.firstUserParts)
                    expected
                    "a cold observation finds the original delegation"

                f.store.QueueFromAgent(child.id, origin, root.id, "follow-up request", now)
                |> ignore

                f.store.AttachQueued child.id |> ignore
                let fullSummary = (f.store.ObserveActive child.id).Value |> fst

                Expect.equal
                    (f.host.ObserveSession(child.id).Value.summary)
                    fullSummary
                    "follow-up input retains the original delegation"

                Expect.isOk (f.host.Rewind(child.id, Some prompt.message.id)) "rewind the child"

                Expect.equal
                    (f.host.ObserveSession(child.id).Value.summary.firstUserParts)
                    expected
                    "a disconnected observation finds the child preview again"

            testCaseTask "observations preserve prepared, live and frozen instruction lengths and provider anchors"
            <| fun () ->
                task {
                    let mutable prefix = String.replicate 500 "instruction "

                    let mutable tools =
                        ToolSnapshot.defaults [ tool "probe" ToolKind.Read TimeSpan.Zero (fun _ _ -> returned "") ]

                    use f =
                        fixture (fun c ->
                            { c with
                                instructions = fun _ _ -> prefix
                                toolSnapshot = fun () -> tools
                            })

                    let s =
                        f.host.CreateSession(
                            { settings PermissionMode.Ask with
                                instructions = Some "session prefix"
                                tools = Set.singleton "probe"
                            },
                            preparedInstructionLength = 17
                        )
                        |> Result.defaultWith failtest

                    let prepared = expectObservation f s.id "prepared publication length"

                    Expect.isLessThan
                        prepared
                        (f.host.ObserveSession(s.id, liveInstructions = true).Value.estimatedTokens)
                        "live renders the prefix"

                    let replyWith input =
                        task {
                            f.model.Reply(fun _ ->
                                let answer = turn "answer" []

                                { answer with
                                    usage = { answer.usage with input = input }
                                })

                            send f s.id "question"
                            do! settle f
                            let request = (f.host.PreviewRequest s.id).Value
                            Expect.isTrue request.anchored "the provider count establishes an anchor"
                            let expected = Context.estimate request.session.head request.request

                            Expect.equal
                                (expectObservation f s.id "anchored observation")
                                expected
                                "reported input and fixed prefix use the maximum"
                        }

                    do! replyWith 1L
                    prefix <- "fresh prefix for the next binding"
                    let beforeReload = expectObservation f s.id "the prefix stays frozen"
                    let previous = List.exactlyOne tools.adapters

                    let replacement =
                        { previous with
                            spec =
                                { previous.spec with
                                    schema = String.replicate 40 " "
                                }
                        }

                    do!
                        f.host.ReplaceToolSnapshot(
                            [ previous.spec ],
                            fun () -> tools <- ToolSnapshot.defaults [ replacement ]
                        )

                    Expect.isGreaterThan
                        (expectObservation f s.id "reloaded tools while the fixed prefix dominates")
                        beforeReload
                        "the fixed prefix includes the replacement schema"

                    do! replyWith 10_000L
                    let anchored = expectObservation f s.id "reported input dominates after reload"
                    Expect.isTrue (f.host.SyncTools(s.id, id)) "refresh the Session's effective binding"
                    let afterTools = expectObservation f s.id "tool sync invalidates the anchor"
                    Expect.isLessThan afterTools anchored "tool sync restores structural estimation"
                    Expect.isFalse (f.host.PreviewRequest s.id).Value.anchored "tool sync clears the anchor"

                    do! replyWith 10_000L

                    Expect.isOk
                        (f.host.Bind(
                            s.id,
                            fun current ->
                                Ok
                                    { current with
                                        workspace = Workspace.Dir("/other", WorkspaceAccess.ReadWrite)
                                    }
                        ))
                        "rebind workdir"

                    expectObservation f s.id "directory rebind invalidates the anchor and frozen prefix"
                    |> ignore

                    Expect.isFalse (f.host.PreviewRequest s.id).Value.anchored "directory rebind clears the anchor"
                }

            testCaseTask "the observation cache evicts idle entries and purges closed and deleted sessions"
            <| fun () ->
                task {
                    use f = fixture id

                    let settings =
                        { settings PermissionMode.Ask with
                            tools = Set.empty
                        }

                    let create () =
                        let session = createdIn f settings

                        let head =
                            f.store
                                .Append(session.id, MessageBody.Notice "stored history", DateTimeOffset.UtcNow)
                                .message

                        expectObservation f session.id "warm cache entry" |> ignore
                        session.id, head

                    let cold, coldHead = create ()
                    let hot, hotHead = create ()

                    for _ in 1..254 do
                        create () |> ignore

                    expectObservation f hot "refresh the active entry" |> ignore
                    create () |> ignore
                    Expect.equal f.host.CachedObservationCount 256 "the observation cache is bounded"

                    withUnreadableBody f coldHead (fun () ->
                        Expect.throws
                            (fun () -> f.host.ObserveSession(cold) |> ignore)
                            "the evicted Session reads its head")

                    withUnreadableBody f hotHead (fun () ->
                        Expect.isSome (f.host.ObserveSession hot) "a recently observed Session stays cached")

                    expectObservation f cold "the evicted entry rebuilds from SQLite" |> ignore
                    f.host.Close hot
                    Expect.equal f.host.CachedObservationCount 255 "close drops the estimate"
                    expectObservation f hot "closed Sessions are still observable" |> ignore
                    Expect.equal f.host.CachedObservationCount 255 "closed observations never repopulate the cache"

                    let! deleted = f.host.Delete(hot, false)
                    Expect.equal deleted (Ok [ hot ]) "delete closes out the stored Session"
                    Expect.isNone (f.host.ObserveSession hot) "a deleted Session has no observation"

                    f.host.DiscardNewSession cold
                    Expect.isNone (f.host.ObserveSession cold) "discard removes the stored Session"
                    Expect.equal f.host.CachedObservationCount 254 "discard purges its estimate"
                }
        ]

let private commandModel onRequest =
    {
        stream =
            fun request _ _ ->
                onRequest request

                let calls =
                    match (List.last request.messages).body with
                    | MessageBody.Input(Source.User, [ Part.Text command ]) -> StoreJson.decodeCalls command
                    | _ -> []

                Task.FromResult(Ok(turn "handled" calls))
    }

let private invoke (f: Fixture) (parent: Session) calls =
    send f parent.id (StoreJson.encodeCalls calls)

let private outcomeOf (f: Fixture) (parent: Session) id =
    f.Bodies parent.id
    |> List.pick (function
        | MessageBody.Result(callId, TaskReply.Finished outcome) when id = callId -> Some outcome
        | _ -> None)

let private signal () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let private discoveryTests =
    let adapter server name description =
        let tool =
            tool name ToolKind.External Timeout.InfiniteTimeSpan (fun _ _ -> returned name)

        { tool with
            source = ToolSource.External(server, server)
            target = fun _ _ -> Ok Target.Nothing
            spec =
                { tool.spec with
                    description = description
                    schema = """{"type":"object","properties":{"path":{"type":"string"}}}"""
                }
        }

    let catalog =
        [
            adapter "github" "issue" "lookup ticket"
            adapter "github" "issue_labels" "list labels"
            adapter "github" "describe" "issue lookup"
            adapter "slack" "excluded" "issue lookup"
        ]
        @ [ for i in 1..9 -> adapter "slack" $"channel_%02d{i}" "chat" ]

    let selected =
        catalog |> List.map _.spec.name |> Set.ofList |> Set.remove "excluded"

    let rule name = { tool = name; pattern = None }
    let search id args = call id BuiltInTool.ToolSearch args

    [
        testCase "discovery rejects malformed arguments and bounds exact names"
        <| fun () ->
            for invalid in
                [
                    "{}"
                    "[]"
                    """{"query":"  "}"""
                    """{"names":[]}"""
                    """{"query":1}"""
                    """{"query":"ok","names":null}"""
                    """{"names":["a",5]}"""
                    """{"names":"a"}"""
                    """{"query":"a","query":"b"}"""
                    """{"query":"ok","extra":false}"""
                    J.objectText [ "names", J.items J.text (List.replicate 21 "x") ]
                ]
                @ [
                    for limit in [ "0"; "21"; "2.5"; "null"; "\"3\"" ] -> """{"query":"ok","limit":""" + limit + "}"
                ] do
                Expect.isError (ToolSearch.parse invalid) invalid

            Expect.isOk
                (ToolSearch.parse (
                    J.objectText [ "limit", J.number 20L; "names", J.items J.text (List.replicate 20 "x") ]
                ))
                "both upper bounds"

        testCase "discovery bounds UTF-8 bytes and ranks at most sixteen distinct case-insensitive terms"
        <| fun () ->
            let parse q =
                ToolSearch.parse (J.objectText [ "query", J.text q ])

            Expect.isOk (parse (String('é', 256))) "512 encoded bytes"

            Expect.equal
                (parse (String('é', 256) + "a"))
                (Error "tool_search query exceeds 512 UTF-8 bytes.")
                "513 encoded bytes"

            let terms, _, _ =
                parse ("issue ISSUE " + ([ 1..20 ] |> List.map string |> String.concat " "))
                |> Result.defaultWith failtest

            Expect.equal
                (Array.toList terms)
                ("issue" :: ([ 1..15 ] |> List.map string))
                "duplicates do not consume distinct term budget"

        testCaseTask "another scheduler operation can rewind the branch while tool_search ranks its candidates"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = fun () -> ToolSnapshot.defaults catalog
                        })

                let runtime = HostRuntime(fun _ e -> failtest e.Message)

                let root =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            tools = selected
                        }

                let append text =
                    (f.store.Append(root.id, MessageBody.Notice text, f.config.clock ())).message.id

                let before, origin = append "before", append "tool turn"
                let ranking = signal ()
                use release = new ManualResetEventSlim(false)
                let mutable checks = 0

                let checkpoint () =
                    // The second checkpoint is inside candidate scoring, after parse and snapshot.
                    if Interlocked.Increment(&checks) = 2 then
                        ranking.SetResult()

                        if not (release.Wait(within)) then
                            failtest "ranker never released the scheduling gate"

                let search =
                    Task.Run(fun () ->
                        HostBuiltIns.search
                            runtime
                            f.store
                            (ToolCatalog(f.config))
                            (Some 0)
                            root.id
                            origin
                            """{"query":"issue"}"""
                            checkpoint)

                try
                    do! ranking.Task.WaitAsync within

                    let rewind =
                        Task.Run(fun () -> runtime.Run(fun () -> f.store.MoveHead(root.id, Some before) |> ignore))

                    do! rewind.WaitAsync within
                finally
                    release.Set()

                let! result = search
                Expect.equal result Outcome.Cancelled "commit rechecks the issuing branch after ranking"
                Expect.isEmpty (f.store.Session root.id).Value.activatedTools "no stale activation"
            }

        testCaseTask "disabled, below and exactly at threshold expose schemas and refuse discovery"
        <| fun () ->
            task {
                for threshold, count in [ None, 12; Some 10, 9; Some 10, 10 ] do
                    let tools = catalog |> List.take count

                    use f =
                        fixture (fun c ->
                            { c with
                                deferredMcpThreshold = threshold
                                toolSnapshot = fun () -> ToolSnapshot.defaults tools
                            })

                    let names = tools |> List.map _.spec.name |> Set.ofList

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Bypass with
                                tools = names.Add BuiltInTool.ToolSearch
                            }

                    f.model.Reply(fun _ -> turn "" [ search "refused" """{"query":"issue"}""" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "discover"
                    do! settle f

                    Expect.equal
                        (f.model.Requests.Head.tools |> List.map _.name |> Set.ofList)
                        names
                        "all selected schemas offered directly"

                    Expect.equal
                        (outcomeOf f s "refused")
                        (Outcome.Denied ToolSearch.unavailable)
                        "availability checked independently of settings"
            }

        testCaseTask "deferred MCP schemas follow activation across requests, compaction, restart and catalog reload"
        <| fun () ->
            task {
                let mutable adapters = catalog
                let mutable prefix = "original"
                let local = tool "local" ToolKind.Read TimeSpan.Zero (fun _ _ -> returned "local")

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = fun () -> ToolSnapshot.defaults (local :: adapters)
                            instructions =
                                fun _ tools ->
                                    if tools.Contains BuiltInTool.ToolSearch then
                                        prefix + " search"
                                    else
                                        prefix
                            rules =
                                fun () ->
                                    { Permissions.empty with
                                        deny = [ rule "channel_09" ]
                                    }
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            tools = selected.Add "local"
                        }

                let preview () = f.host.PreviewRequest(s.id).Value

                let specs (request: ModelRequest) =
                    request.tools |> List.map (fun spec -> spec.name, spec) |> Map.ofList

                let first = preview ()
                let discovery = (specs first.request)[BuiltInTool.ToolSearch]

                Expect.equal
                    (first.request.tools |> List.map _.name)
                    [ "local"; BuiltInTool.ToolSearch ]
                    "initial disclosure"

                Expect.equal
                    discovery.description
                    (ToolSearch.spec.description + " Deferred MCP servers: github (3), slack (9).")
                    "stable server inventory"

                Expect.equal (f.host.ContextBreakdown(s.id).Value.mcpToolsTokens) 0L "no external schemas charged"

                Expect.contains
                    (f.host.UnavailableBuiltInTools s)
                    BuiltInTool.ToolSearch
                    "internal discovery stays out of the checklist"

                f.model.Reply(fun _ ->
                    prefix <- "changed"

                    turn
                        ""
                        [
                            call "permitted" "channel_03" "{}"
                            call "denied" "channel_09" "{}"
                            search "keyword" """{"query":"  GiTHub\tISSUE ","limit":2}"""
                        ])

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            search
                                "named"
                                """{"names":["describe","excluded","absent","issue","describe"],"query":"channel","limit":3}"""
                            search "parallel" """{"names":["channel_05"]}"""
                        ])

                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "discover"
                do! settle f

                Expect.equal
                    (outcomeOf f s "permitted")
                    (Outcome.Returned [ Part.Text "channel_03" ])
                    "permitted direct call"

                Expect.equal
                    (outcomeOf f s "denied")
                    (Outcome.Denied "A deny rule blocks channel_09.")
                    "direct call still checks policy"

                let result id =
                    match outcomeOf f s id with
                    | Outcome.Returned [ Part.Text json ] -> System.Text.Json.JsonElement.Parse json
                    | other -> failtestf "Expected an inline discovery result for %s, got %O" id other

                let loaded (result: System.Text.Json.JsonElement) =
                    [
                        for row in result.GetProperty("loaded").EnumerateArray() ->
                            row.GetProperty("name").GetString() |> nonNull,
                            row.GetProperty("already_loaded").GetBoolean()
                    ]

                let keyword = result "keyword"

                Expect.equal
                    (loaded keyword)
                    [ "issue", false; "issue_labels", false ]
                    "name matches precede description-only hits"

                Expect.equal
                    (keyword.GetProperty("total_matches").GetInt32())
                    3
                    "all tokens match across server, name and description"

                Expect.isTrue (keyword.GetProperty("truncated").GetBoolean()) "limit applied after counting"

                Expect.equal
                    (keyword.GetProperty("loaded").[0].GetProperty("server").GetString() |> nonNull)
                    "github"
                    "server returned"

                Expect.equal
                    (keyword.GetProperty("loaded").[0].GetProperty("description").GetString()
                     |> nonNull)
                    "lookup ticket"
                    "description returned"

                let named = result "named"

                Expect.equal
                    (loaded named)
                    [ "describe", false; "issue", true; "channel_01", false ]
                    "exact names first, then ordinal keyword results"

                Expect.equal (named.GetProperty("total_matches").GetInt32()) 11 "unique matches"

                Expect.equal
                    (StoreJson.readStrings (named.GetProperty("not_found").GetRawText()))
                    [ "excluded"; "absent" ]
                    "only selected tools searchable"

                let second = specs f.model.Requests[1]
                Expect.equal second["issue"] catalog.Head.spec "full schema available on the next model step"
                Expect.equal second[BuiltInTool.ToolSearch] discovery "discovery schema and description stay stable"

                let activated =
                    set [ "describe"; "issue"; "issue_labels"; "channel_01"; "channel_05" ]

                let expected =
                    catalog
                    |> List.filter (fun a -> activated.Contains a.spec.name)
                    |> List.map _.spec

                let offered = preview ()
                Expect.equal (f.store.Session s.id).Value.activatedTools activated "parallel search union is durable"
                Expect.isTrue offered.frozen "prefix stays frozen"

                Expect.allEqual
                    (f.model.Requests |> List.map _.instructions)
                    first.request.instructions
                    "original prefix across activation"

                let chars =
                    expected
                    |> List.sumBy (fun spec -> spec.name.Length + spec.description.Length + spec.schema.Length)

                Expect.equal
                    (f.host.ContextBreakdown(s.id).Value.mcpToolsTokens)
                    (int64 ((chars + 3) / 4))
                    "exact loaded schema estimate"

                f.model.Reply(fun _ -> turn "summary" [])
                Expect.isOk (f.host.Compact s.id) "compact"
                do! settle f

                Expect.isTrue
                    (f.Bodies s.id
                     |> List.exists (function
                         | MessageBody.Summary _ -> true
                         | _ -> false))
                    "compaction committed"

                Expect.equal (preview ()).request.tools offered.request.tools "compaction preserves disclosure"

                let child = childOf f s
                Expect.isEmpty child.activatedTools "children start undisclosed"

                Expect.equal
                    (f.host.PreviewRequest(child.id).Value.request.tools |> List.map _.name)
                    [ "local" ]
                    "children receive no MCP or search"

                f.CloseStore()
                use reopened = Store.Open f.directory
                use host = new Host(reopened, f.config)
                let preview () = host.PreviewRequest(s.id).Value

                Expect.equal
                    (preview ()).request.tools
                    offered.request.tools
                    "host restart preserves the loaded schemas"

                let retire names =
                    let removed, remaining =
                        adapters |> List.partition (fun a -> Set.contains a.spec.name names)

                    host.ReplaceToolSnapshot(removed |> List.map _.spec, fun () -> adapters <- remaining)

                f.model.Reply(fun _ -> turn "ready" [])
                host.Send(s.id, [ Part.Text "resume" ]) |> Result.defaultWith failtest |> ignore
                let! idle = host.WhenIdle within
                Expect.isTrue (idle && (preview ()).frozen) "restarted host froze the discovery prefix"
                do! retire (set [ "issue"; "channel_08" ])
                let direct = preview ()
                Expect.isFalse ((specs direct.request).ContainsKey "issue") "retired schema disappears"

                Expect.isFalse
                    ((specs direct.request).ContainsKey BuiltInTool.ToolSearch)
                    "catalog reload crossed the threshold"

                Expect.isFalse direct.frozen "crossing the threshold invalidates the discovery prefix"
                Expect.isTrue (host.SyncTools(s.id, Set.remove "issue_labels")) "deselect another loaded tool"
                Expect.isFalse ((specs (preview ()).request).ContainsKey "issue_labels") "deselection removes schema"
                Expect.equal direct.request.instructions "changed" "discovery instructions removed"

                Expect.equal
                    (reopened.Session s.id).Value.activatedTools
                    activated
                    "reload and deselection preserve monotonic activations"
            }

        testCaseTask "discovery honors explicit ask and deny even in bypass mode"
        <| fun () ->
            task {
                let mutable rules =
                    { Permissions.empty with
                        ask = [ rule BuiltInTool.ToolSearch ]
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = (fun () -> ToolSnapshot.defaults catalog)
                            rules = fun () -> rules
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            tools = selected
                        }

                f.model.Reply(fun _ -> turn "" [ search "ask" """{"names":["issue"]}""" ])
                send f s.id "approval"

                do!
                    eventually
                        (fun () ->
                            f.events
                            |> Seq.exists (function
                                | Event.PermissionRequested _ -> true
                                | _ -> false))
                        "discovery awaits approval"

                Expect.isEmpty (f.store.Session s.id).Value.activatedTools "approval precedes activation"
                let pending = f.store.Tasks s.id |> List.exactlyOne
                f.model.Reply(fun _ -> turn "done" [])
                Expect.isOk (f.host.Answer(pending.id, true)) "approve"
                do! settle f

                rules <-
                    { Permissions.empty with
                        deny = [ rule BuiltInTool.ToolSearch ]
                    }

                f.model.Reply(fun _ -> turn "" [ search "deny" """{"names":["describe"]}""" ])
                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "policy changed"
                do! settle f
                Expect.equal (outcomeOf f s "deny") (Outcome.Denied "A deny rule blocks tool_search.") "explicit deny"

                Expect.equal
                    (f.store.Session s.id).Value.activatedTools
                    (Set.singleton "issue")
                    "only approved search activated tools"
            }
    ]

let private privateChildTests =
    [
        testCaseTask "a private writer edits the same checkout across turns and its parent manages its lifetime"
        <| fun () ->
            task {
                let worker = FakeModel()
                let seals = ConcurrentQueue<string>()

                let parentModel = commandModel ignore

                use f =
                    fixtureWithStore (fun store cfg ->
                        let writer =
                            { tool "write" ToolKind.Edit Timeout.InfiniteTimeSpan (fun _ _ -> returned "written") with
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
                            acquireWorktree =
                                fun (SessionId id) repo _ ->
                                    let wt: WorktreeRef =
                                        {
                                            id = id
                                            repoRoot = repo
                                            path = Path.Combine(store.Directory, id)
                                            baseCommit = "base"
                                        }

                                    Directory.CreateDirectory wt.path |> ignore

                                    store.RegisterWorktree(wt, None, cfg.clock ())
                                    |> Result.bind (fun () -> store.ActivateWorktree(id, cfg.clock ()))
                                    |> Result.map (fun () -> wt)
                                    |> Task.FromResult
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                            sealWorktree =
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

                let invoke calls =
                    send f parent.id (StoreJson.encodeCalls calls)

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

                invoke [ call "bind" "agent_manage" binding ]
                do! settle f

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
                    let worker = FakeModel()
                    let parentModel = commandModel parentRequests.Enqueue

                    use f =
                        fixture (fun c ->
                            { c with
                                model = fun s -> if s.model = "worker" then worker.Adapter else parentModel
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
                            acquireWorktree = acquireWorktree store
                            sealWorktree =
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
                    f.host.Rewind(parent.id, kept) |> Result.defaultWith failtest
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
                                acquireWorktree = acquireWorktree store
                                sealWorktree =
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
                                applyWorktree = fun _ _ _ -> Task.FromResult(Ok "applied")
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
                    f.store.SpawnChildSession(
                        { root.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        },
                        root.id,
                        origin,
                        "work",
                        true,
                        now,
                        SpawnContext.Fresh,
                        SessionId "auto"
                    )
                    |> Result.defaultWith failtest

                f.store.AttachQueued child.id |> ignore

                f.store.Append(child.id, MessageBody.Assistant(turn "saved answer" []), now)
                |> ignore

                if closed then
                    f.store.CloseSessions([ child.id ], now) |> ignore

                let reports () =
                    f.Bodies root.id
                    |> List.filter (function
                        | MessageBody.Input(Source.Peer _, _) -> true
                        | _ -> false)

                Expect.isEmpty (reports ()) "saved answer awaits delivery"

                for _ in 1..2 do
                    use restarted = new Host(f.store, f.config)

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

        testCaseTask "one-shot child drains a settled background task whose notification is still in flight"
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

                    Expect.isFalse
                        (f.store.Session child.id).Value.closed
                        "the pending notification keeps the child open"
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
                                acquireWorktree = acquireWorktree store
                                sealWorktree =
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
                            sealWorktree =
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

                let root = createdIn f (settings PermissionMode.Ask)

                let wt =
                    acquireWorktree f.store (SessionId "writer") "/repo" CancellationToken.None
                    |> _.Result
                    |> Result.defaultWith failtest

                let origin =
                    f.store.Append(root.id, MessageBody.Notice "delegate", f.config.clock ()).message.id

                let child =
                    f.store.CreateSession(
                        { root.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        },
                        Some root.id,
                        None,
                        f.config.clock (),
                        origin = origin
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
                            |> List.find (fun t -> TaskState.isWaiting t.state)

                        f.host.Answer(prompt.id, true) |> Result.defaultWith failtest
                        do! settle f
                    }

                f.model.Reply(fun _ -> turn "" [ close "close"; follow ])
                f.model.Reply(fun _ -> turn "done" [])
                send f root.id "close"
                do! settle f

                let deferred =
                    f.store.UnfinishedTasks root.id |> List.find (fun t -> t.name = "agent_send")

                Expect.equal deferred.state TaskState.Approved "authorized send deferred"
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
                f.store.CreateAgentSession(root.settings, root.id, origin, "round 1", now, SpawnContext.Fresh)
                |> Result.defaultWith failtest

            f.store.AttachQueued child.id |> List.exactlyOne |> ignore
            let follow = f.store.QueueFromAgent(child.id, origin, root.id, "round 2", now)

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
                use host = new Host(store, f.config)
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
                    use restarted = new Host(f.store, f.config)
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

                Expect.stringContains (Loop.textOf parts) "final answer is unknown" "interruption report"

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
                f.store.CreateAgentSession(
                    child.settings,
                    parent,
                    origin,
                    prompt,
                    f.config.clock (),
                    SpawnContext.Fresh
                )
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

            f.store.QueueFromAgent(follow.id, branch, root.id, "attached second prompt", f.config.clock ())
            |> ignore

            f.store.AttachQueued follow.id |> ignore

            let abandonedOrigin =
                f.store.Append(root.id, MessageBody.Notice "abandoned", f.config.clock ()).message.id

            let stale = interrupted root.id abandonedOrigin "stale first turn"
            f.store.MoveHead(root.id, Some branch) |> ignore
            let ids = [ root.id; child.id; sibling.id; follow.id; stale.id ]
            let snapshot () = ids |> List.map f.store.Log

            let restart () =
                use host = new Host(f.store, f.config)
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
                (List.sort [ child.id; sibling.id; follow.id ])
                "one report each from the active branch"

            Expect.contains
                (f.Bodies sibling.id)
                (MessageBody.Input(Source.Peer(PeerOrigin.Session root.id), [ Part.Text "queued first prompt" ]))
                "queued input preserved"

            let before = snapshot ()
            restart ()
            Expect.equal (snapshot ()) before "no additional messages or notices"
    ]

let private worktreeReclamationTests =
    let owned (f: Fixture) =
        let wt =
            acquireWorktree f.store (SessionId "writer") "/repo" CancellationToken.None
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
                            applyWorktree =
                                fun wt target ct ->
                                    task {
                                        calls.Enqueue wt.id
                                        gate.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync(ct)
                                        return Ok target
                                    }
                            reclaimWorktree = fun _ _ -> Task.FromResult(Error "cannot remove checkout")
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
                            applyWorktree =
                                fun wt path _ ->
                                    applied.Enqueue(wt.id, path)
                                    Task.FromResult(if conflict then Error "conflict" else Ok "one file")
                        })

                let parent = createdIn f (settings PermissionMode.Bypass)

                let! acquired =
                    acquireWorktree f.store (SessionId "patch") "/work" CancellationToken.None

                let wt = acquired |> Result.defaultWith failtest

                let origin =
                    f.store.Append(parent.id, MessageBody.Notice "delegate", f.config.clock ())

                let child =
                    f.store.CreateSession(
                        { parent.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        },
                        Some parent.id,
                        None,
                        f.config.clock (),
                        origin = origin.message.id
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

                f.host.Bind(parent.id, fun s -> Ok { s with mode = PermissionMode.Ask })
                |> Result.defaultWith failtest

                apply parent "keep" None

                do!
                    eventually
                        (fun () ->
                            f.store.UnfinishedTasks parent.id
                            |> List.exists (fun t -> TaskState.isWaiting t.state))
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
                            maxActiveWorktrees = Some 2
                            acquireWorktree =
                                fun (SessionId id) dir ct ->
                                    task {
                                        let wt =
                                            {
                                                id = id
                                                repoRoot = dir
                                                path = "/trees/" + id
                                                baseCommit = "base"
                                            }

                                        store.ReserveWorktree(wt, c.clock ()) |> Result.defaultWith failtest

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
                    let! second = acquire "second"
                    Expect.isOk second "one more physical checkout fits"
                    let! third = acquire "third"
                    Expect.isError third "two distinct active or creating rows exhaust capacity"
                finally
                    release.TrySetResult() |> ignore

                let! resumed = first
                Expect.isOk resumed "first checkout activates"
            }

        testCaseTask "host admission limits concurrent spawns through an uncapped custom reservation hook"
        <| fun () ->
            task {
                let entered, release = signal (), signal ()
                let mutable calls = 0

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            maxActiveWorktrees = Some 1
                            model = fun _ -> commandModel ignore
                            acquireWorktree =
                                fun (SessionId id) repo ct ->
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
                                            store.ReserveWorktree(wt, c.clock ())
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

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            maxActiveWorktrees = Some 1
                            model = fun s -> if s.model = "worker" then worker.Adapter else parentModel
                            acquireWorktree =
                                fun id dir ct ->
                                    acquisitions.Enqueue id
                                    acquireWorktree store id dir ct
                            sealWorktree = fun _ _ -> Task.FromResult(Ok { clean = true; diffSummary = None })
                        })

                let reserve n =
                    let id = string n

                    let wt: WorktreeRef =
                        {
                            id = id
                            baseCommit = "base"
                            repoRoot = "/work"
                            path = "/trees/" + id
                        }

                    f.store.ReserveWorktree(wt, f.config.clock (), maxActive = 1)
                    |> Result.map (fun () -> wt)

                let! attempts = [| for i in 1..12 -> Task.Run(fun () -> reserve i) |] |> Task.WhenAll
                let wt = attempts |> Array.choose Result.toOption |> Array.exactlyOne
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

        testCaseTask "directory-mounted Group member blocks auto reclaim, explicit reclaim and delete"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            sealWorktree = fun _ _ -> Task.FromResult(Ok { clean = true; diffSummary = None })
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

                Expect.equal (f.host.OpenWorktreeBorrowerCount wt.id) 1 "overlapping directory borrower"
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
                                sealWorktree =
                                    fun _ _ ->
                                        Task.FromResult(
                                            Ok
                                                {
                                                    clean = false
                                                    diffSummary = Some "edit"
                                                }
                                        )
                                applyWorktree = fun _ _ _ -> Task.FromResult(Ok "applied")
                                reclaimWorktree = fun _ _ -> Task.FromResult(Ok())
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
                                sealWorktree = fun _ _ -> Task.FromResult(Ok { diffSummary = summary; clean = clean })
                                reclaimWorktree =
                                    fun wt _ ->
                                        removals.Enqueue wt.id
                                        Task.FromResult(Ok())
                            })

                    let wt, owner = owned f

                    let row () =
                        f.host.ListWorktrees() |> List.exactlyOne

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
                        (f.host.OpenWorktreeBorrowerCount wt.id)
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
                            sealWorktree = fun _ _ -> Task.FromResult(Ok { diffSummary = None; clean = true })
                            reclaimWorktree =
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

let private unifiedHostTests =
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

                let s = createdIn f (settings PermissionMode.Auto)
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

                f.host.PostGroupMessage(group, "group request", GroupDispatch.All GroupOrder.Parallel)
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

                Expect.isTrue (f.store.HasAttachedInput(s.id, receipt.message.id)) "peer receipt attached"

                f.CloseStore()
                use reopened = Store.Open f.directory
                use recovered = new Host(reopened, f.config)
                Expect.isTrue (reopened.HasAttachedInput(s.id, receipt.message.id)) "Peer receipt survives restart"
                Expect.isFalse (recovered.Busy()) "startup does not reschedule the attached Peer input"
            }

        testCaseTask "adapter facts persist with a failed task and reach the terminal TaskChanged event"
        <| fun () ->
            task {
                let facts = TaskFacts.Shell(Some 17, false)

                let adapter =
                    { tool "probe" ToolKind.Read within (fun _ _ -> failtest "unused") with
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

                let parent = createdIn f (settings PermissionMode.Ask)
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
                                        }
                            acquireWorktree =
                                fun (SessionId id) repo _ ->
                                    let wt: WorktreeRef =
                                        {
                                            id = id
                                            repoRoot = repo
                                            path = Path.Combine(store.Directory, "managed")
                                            baseCommit = "abc"
                                        }

                                    let now = config.clock ()

                                    store.RegisterWorktree(wt, None, now)
                                    |> Result.bind (fun () ->
                                        Directory.CreateDirectory wt.path |> ignore
                                        File.WriteAllText(Path.Combine(wt.path, "change"), "persist")
                                        store.ActivateWorktree(wt.id, now))
                                    |> Result.map (fun () -> wt)
                                    |> Task.FromResult
                            sealWorktree =
                                fun wt _ ->
                                    calls.Enqueue("seal " + wt.id)

                                    Task.FromResult(
                                        Ok
                                            {
                                                diffSummary = Some "1 file changed"
                                                clean = false
                                            }
                                    )
                            reclaimWorktree =
                                fun wt _ ->
                                    calls.Enqueue("reclaim " + wt.id)
                                    Directory.Delete(wt.path, true)
                                    Task.FromResult(Ok())
                        })

                let parent = createdIn f (settings PermissionMode.Ask)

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
                    (child.settings.mode, child.settings.tools)
                    (PermissionMode.Ask, Set.singleton "probe")
                    "resolver cannot escalate mode or tools"

                let record = f.store.Tasks parent.id |> List.exactlyOne

                Expect.isNone record.facts "spawn has no task-specific facts"

                let receipt =
                    J.objectText
                        [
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
                Expect.isOk (f.host.Rewind(parent.id, None)) "abandon spawn"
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
                    Some parent.id,
                    None,
                    now,
                    origin = origin.message.id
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
                    let mutable onCleared = ignore

                    let writer =
                        tool "writer" ToolKind.Edit TimeSpan.Zero (fun _ token ->
                            task {
                                use _cancel = token.Register(fun () -> stopped.TrySetResult() |> ignore)
                                entered.SetResult()
                                do! release.Task
                                return Outcome.Returned [ Part.Text "last write" ]
                            })

                    use f =
                        fixture (fun c ->
                            { c with
                                onSessionCleared = fun id -> onCleared id
                                toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                                sealWorktree =
                                    fun wt _ ->
                                        seals.Enqueue wt.id

                                        Task.FromResult(
                                            Ok
                                                {
                                                    diffSummary = Some "captured"
                                                    clean = false
                                                }
                                        )
                                reclaimWorktree =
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

                    let mutable reentrantReclaim = None

                    onCleared <-
                        fun id ->
                            if id = s.id then
                                reentrantReclaim <-
                                    Some(f.host.ReclaimWorktree(wt.id, CancellationToken.None).GetAwaiter().GetResult())

                    f.model.Reply(fun _ -> turn "" [ call "write" "writer" "{}" ])
                    f.model.Reply(fun _ -> turn "wait" [])
                    send f s.id "start"

                    try
                        do! entered.Task.WaitAsync within
                        do! eventually (fun () -> not (f.host.IsStepping s.id)) "parent step ended"

                        if rewind then
                            Expect.isOk (f.host.Rewind(s.id, None)) "rewind while background writer runs"
                        else
                            f.host.Close s.id

                        do! stopped.Task.WaitAsync within

                        Expect.equal
                            reentrantReclaim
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
                        onCleared <- ignore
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
                        use restarted = new Host(reopened, f.config)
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
                            (HostWorktrees(reopened, f.config).CanWrite wt)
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
                            sealWorktree = fun _ _ -> Task.FromResult(Error "capture failed")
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
                    acquireWorktree f.store (SessionId "failed-tree") "/repo" CancellationToken.None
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
                    Expect.isFalse (HostWorktrees(f.store, f.config).CanWrite wt) "failed capture remains sealed"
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
                        Workspace.Dir("/repo", WorkspaceAccess.ReadOnly), PermissionMode.Ask
                        Workspace.Dir("/repo", WorkspaceAccess.ReadWrite), PermissionMode.Plan
                    ] do
                    let calls = ConcurrentQueue<SessionId>()

                    use f =
                        fixture (fun config ->
                            { config with
                                acquireWorktree =
                                    fun id _ _ ->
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
                    for kind in
                        [
                            ToolKind.Read
                            ToolKind.ReadWithoutWorkspace
                            ToolKind.Shell
                            ToolKind.Edit
                            ToolKind.Harness
                        ] -> tool (string kind) kind within (fun _ _ -> returned "ok")
                ]

            let catalog =
                ToolCatalog(
                    { f.config with
                        toolSnapshot = fun () -> ToolSnapshot.defaults adapters
                    }
                )

            let root =
                createdIn
                    f
                    { settings PermissionMode.Bypass with
                        workspace = Workspace.None
                    }

            Expect.equal
                (catalog.Adapters root |> Map.keys |> Set.ofSeq)
                (set [ "ReadWithoutWorkspace"; "Harness" ])
                "no file or shell adapter"

            Expect.equal f.config.maxActiveWorktrees (Some 16) "default worktree capacity"
            Expect.equal f.config.maxGroupAutoHops (Some 24) "default relay limit"
    ]

let private groupTests =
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
                            readableWakeTrees = Some probe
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
                            instructions = fun _ names -> String.concat "," names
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
                        TaskState.Running,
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
                    (f.host.SendWhenIdle(root.id, Source.User, [], { id = "p"; digest = "p" }, None, None))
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
        testCaseTask "a note-only terminal yield survives restart at tool-result commit"
        <| fun () ->
            task {
                let restartDir storeDir = Path.Combine(storeDir, "restart")

                use f =
                    fixtureWithStore (fun store c ->
                        { c with
                            publish =
                                fun event ->
                                    c.publish event

                                    match event with
                                    | Event.MessageAppended {
                                                                message = {
                                                                              body = MessageBody.Result("yield", _)
                                                                          }
                                                            } ->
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
                                    | _ -> ()
                        })

                create f [ "first", false; "next", false ] |> ignore
                f.model.Reply(fun _ -> turn "" [ call "yield" "group_post" """{"message":"handoff","wait":true}""" ])
                f.model.Reply(fun _ -> turn "next reply" [])
                post f "start" (serial [ "first"; "next" ]) |> ignore
                do! settle f
                Expect.hasLength f.model.Requests 2 "note-only wait yields immediately"
                use store = Store.Open(restartDir f.directory)
                let pending = store.GroupPendingWakes id |> List.exactlyOne

                Expect.equal
                    (pending.sessionId, pending.triggerSeq, pending.attachedSeq)
                    (sid "next", 2L, None)
                    "atomic handoff"

                let model = FakeModel()
                model.Reply(fun _ -> turn "recovered reply" [])

                use restarted =
                    new Host(store, HostConfig.defaults store (fun _ -> model.Adapter) [])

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
                use recovered = new Host(f.store, f.config)
                let! idle = recovered.WhenIdle within
                Expect.isTrue idle "pending work ran on startup"
                use again = new Host(f.store, f.config)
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
                    | "rewind" -> f.host.Rewind(sid "first", None) |> Result.defaultWith failtest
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
                                fun _ scope ->
                                    Ok
                                        { scope with
                                            worktreeRoot = Some "/managed"
                                            readablePaths = [ "/managed/owned"; "/data/memory/project" ]
                                            protectedPaths = [ "/data" ]
                                        }
                            toolSnapshot = fun () -> ToolSnapshot.defaults [ writer ]
                            sealWorktree =
                                fun wt _ ->
                                    sealedIds.Enqueue wt.id
                                    Task.FromResult(Ok { diffSummary = None; clean = true })
                            reclaimWorktree =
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

let tests =
    testList
        "host"
        [
            testList "worktree reclamation/integration" worktreeReclamationTests
            testList "private children/integration" privateChildTests
            testList "group scheduling/integration" groupTests
            testList "unified host/integration" unifiedHostTests
            testList "tool discovery/e2e" discoveryTests
            testList "todo/unit" todoTests
            delegationPolicyTests
            testList "shared root budget/unit" rootBudgetTests
            testList "cache and hooks/unit" (compactionTests @ hookTests)
            observationTests
            testList "lifecycle/e2e" (inlineDeadlineTest :: lifecycleRegressions)
            testList "tool retirement/integration" [ retirementTests ]
            testList "compaction/e2e" compactionFallbackTests
            testList "session history/e2e" historyTests
            yieldTests
            testList
                "unit"
                [
                    testCaseTask "settlement I/O failure reaches waiters and host diagnostics after release"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let session = createdIn f (settings PermissionMode.Ask)
                            let call = call "c" "probe" "{}"
                            let time = DateTimeOffset.UtcNow

                            let origin =
                                f.store.Append(session.id, MessageBody.Assistant(turn "" [ call ]), time)

                            let row = f.store.CreateTask(session.id, call, TaskState.Running, origin.message.id)
                            use runner = new HostTaskRunner(f.store, f.config, CancellationToken.None)

                            let diagnosed =
                                TaskCompletionSource<SessionId * exn>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let runtime = HostRuntime(fun id error -> diagnosed.SetResult(id, error))
                            let failure = IOException "injected settlement failure"
                            let mutable reported = false

                            let completion, worker =
                                runner.Start(
                                    row,
                                    CancellationToken.None,
                                    (fun _ -> true),
                                    (fun _ _ -> Task.FromResult(ToolResult.ofOutcome (Outcome.Returned []))),
                                    (fun _ -> raise failure),
                                    (fun outcome release ->
                                        release ()
                                        Expect.isNone outcome "uncommitted outcome withheld"
                                        Report.None),
                                    (fun _ -> reported <- true)
                                )

                            runtime.Track(session.id, worker)
                            let! owner, error = diagnosed.Task.WaitAsync within
                            Expect.equal owner session.id "correct Session"
                            Expect.isTrue (obj.ReferenceEquals(error, failure)) "original exception"

                            Expect.throwsT<IOException>
                                (fun () -> completion.GetAwaiter().GetResult())
                                "faulted completion"

                            Expect.equal runner.Counts (0, 0) "leaf slot released"
                            Expect.isFalse (runner.IsActive row.id) "token removed"
                            Expect.isFalse reported "no success notification"

                            Expect.equal
                                (f.store.Task row.id).Value.state
                                TaskState.Running
                                "durable state available for recovery"
                        }

                    testCaseTask "suspended settlement faults drain the turn and wait for throwing fault subscribers"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let finish =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let announced =
                                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                            use releaseSubscriber = new ManualResetEventSlim()
                            let mutable executions = 0

                            let adapter =
                                tool "run" ToolKind.External Timeout.InfiniteTimeSpan (fun _ cancellation ->
                                    task {
                                        Interlocked.Increment(&executions) |> ignore
                                        entered.SetResult()
                                        do! finish.Task.WaitAsync cancellation
                                        return Outcome.Returned []
                                    })

                            use f =
                                fixture (fun config ->
                                    { config with
                                        toolSnapshot = fun () -> ToolSnapshot.defaults [ adapter ]
                                        publish =
                                            fun event ->
                                                config.publish event

                                                match event with
                                                | Event.SessionFault(_, message) ->
                                                    announced.SetResult message

                                                    if not (releaseSubscriber.Wait within) then
                                                        failtest "subscriber was never released"

                                                    invalidOp "injected subscriber fault"
                                                | _ -> ()
                                    })

                            let session = createdIn f (settings PermissionMode.Ask)
                            f.model.Reply(fun _ -> turn "" [ call "c" "run" "{}" ])
                            let receipt = sendWhenIdle f session.id "approve tool"
                            do! settle f
                            let record = f.store.Tasks session.id |> List.exactlyOne
                            f.host.Answer(record.id, true) |> Result.defaultWith failtest
                            do! entered.Task.WaitAsync within
                            do! eventually (fun () -> not (f.host.IsStepping session.id)) "approved worker is parked"

                            let execute sql =
                                f.store.WriteTransaction(fun tx ->
                                    StoreSql.execute tx sql [] |> ignore
                                    Ok())
                                |> Result.defaultWith failtest

                            execute
                                "CREATE TRIGGER refuse_settle BEFORE UPDATE OF done ON tasks WHEN NEW.done=1 BEGIN SELECT RAISE(ABORT,'suspended settle fault'); END"

                            let steps = f.host.WhenStepsIdle within
                            finish.SetResult()

                            try
                                let! message = announced.Task.WaitAsync within
                                Expect.stringContains message "suspended settle fault" "fault reached the subscriber"
                                let! idle = steps
                                Expect.isTrue idle "suspended turn released its waiters"
                                let! idle = f.host.WhenIdle TimeSpan.Zero
                                Expect.isFalse idle "fault publication still owns work"
                            finally
                                releaseSubscriber.Set()

                            do! settle f
                            Expect.equal (f.store.Task record.id).Value.state TaskState.Running "no fabricated outcome"
                            Expect.hasLength f.model.Requests 1 "failed settlement stops the turn"

                            Expect.contains
                                f.events
                                (Event.TurnFinished(session.id, receipt.message.id))
                                "client receipt released"

                            (f.host :> IDisposable).Dispose()
                            execute "DROP TRIGGER refuse_settle"
                            use _restarted = new Host(f.store, f.config)
                            let unknown = Outcome.Unknown Recovery.interrupted

                            Expect.equal
                                (f.store.Task record.id).Value.state
                                (TaskState.Done unknown)
                                "restart reconciles the row"

                            Expect.contains
                                (f.Bodies session.id)
                                (MessageBody.Result("c", TaskReply.Finished unknown))
                                "restart pairs the tool call"

                            Expect.equal executions 1 "the approved effect was never replayed"
                        }

                    testCaseTask "host publishes settlement persistence failures without reporting a cancelled tool"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let session = createdIn f (settings PermissionMode.Bypass)

                            f.store.WriteTransaction(fun tx ->
                                StoreSql.execute
                                    tx
                                    "CREATE TRIGGER refuse_settle BEFORE UPDATE OF done ON tasks WHEN NEW.done=1 BEGIN SELECT RAISE(ABORT,'injected settle fault'); END"
                                    []
                                |> ignore

                                Ok())
                            |> Result.defaultWith failtest

                            f.model.Reply(fun _ -> turn "" [ call "c" "probe" "{}" ])
                            send f session.id "run tool"

                            do!
                                eventually
                                    (fun () ->
                                        f.events
                                        |> Seq.exists (function
                                            | Event.SessionFault(id, reason) when id = session.id ->
                                                reason.Contains("injected settle fault")
                                            | _ -> false))
                                    "live fault publication"

                            do! eventually (fun () -> not (f.host.IsStepping session.id)) "step released"
                            let record = f.store.Tasks session.id |> List.exactlyOne
                            Expect.equal record.state TaskState.Running "startup recovery owns the unfinished task"

                            Expect.contains
                                (f.Bodies session.id)
                                (MessageBody.Result("c", TaskReply.Started(record.id, record.output)))
                                "durable handle is preserved"

                            Expect.equal f.model.Requests.Length 1 "failed inline settlement stops the current turn"
                        }

                    testCaseTask "server cooldown above the budget stops after one request and surfaces the wait"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let session = createdIn f (settings PermissionMode.Ask)

                            f.model.Fail
                                {
                                    kind = ProviderErrorKind.RateLimit
                                    started = false
                                    message = "busy"
                                    retryAfter = Some(TimeSpan.FromSeconds 61.)
                                }

                            send f session.id "try"

                            do!
                                eventually
                                    (fun () ->
                                        f.Bodies session.id
                                        |> List.exists (function
                                            | MessageBody.Notice reason -> reason.Contains("00:01:01")
                                            | _ -> false))
                                    "cooldown notice"

                            Expect.equal f.model.Requests.Length 1 "one provider request"

                            Expect.isFalse
                                (f.events
                                 |> Seq.exists (function
                                     | Event.Retry _ -> true
                                     | _ -> false))
                                "no early retry scheduled"
                        }

                    testCaseTask
                        "turn settlement can publish and query scheduling state with all 128 admission slots occupied"
                    <| fun () ->
                        task {
                            let mutable inspect = ignore
                            let checkedPublication = signal ()

                            use f =
                                fixture (fun c ->
                                    let publish event =
                                        c.publish event

                                        match event with
                                        | Event.SessionChanged _ -> inspect ()
                                        | _ -> ()

                                    { c with publish = publish })

                            let session = createdIn f (settings PermissionMode.Ask)
                            let runtime = f.host.Runtime
                            let admission = runtime.Owner.AdmissionWriter

                            inspect <-
                                fun () ->
                                    if not checkedPublication.Task.IsCompleted then
                                        for _ in 1..128 do
                                            Expect.isTrue
                                                (admission.TryWrite ignore)
                                                "fill ordinary admission without waking its reader"

                                        Expect.isFalse (admission.TryWrite ignore) "ordinary lane is full"

                                        Expect.isFalse
                                            (f.host.IsStepping session.id)
                                            "publication observes the released step"

                                        checkedPublication.SetResult()

                            f.model.Reply(fun _ -> turn "side reply" [])
                            let result = f.host.SideQuestion(session.id, "question", CancellationToken.None)

                            try
                                do! checkedPublication.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                            finally
                                runtime.Owner.Settle ignore

                            let! answer = result.WaitAsync within
                            Expect.isOk answer "the entire step and its tracked worker settle"
                            do! settle f
                        }

                    testCaseTask "shutdown seals admission before a blocked cancellation callback and after disposal"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
                            let g = GroupId "sealed"
                            f.host.CreateGroup(g, "before", []) |> Result.defaultWith failtest |> ignore
                            let ready, canceling = signal (), signal ()
                            use release = new ManualResetEventSlim()

                            f.model.ReplyAsync(fun _ ct ->
                                task {
                                    use _registration =
                                        ct.Register(fun () ->
                                            canceling.TrySetResult() |> ignore
                                            release.Wait(within) |> ignore)

                                    ready.SetResult()

                                    do! canceling.Task
                                    ct.ThrowIfCancellationRequested()

                                    return turn "unreachable" []
                                })

                            send f s.id "start"
                            do! ready.Task.WaitAsync within
                            let shutdown = Task.Run(fun () -> (f.host :> IDisposable).Dispose())

                            let rejected () =
                                let receipt = { id = "late"; digest = "digest" }
                                Expect.isError (f.host.Send(s.id, [ Part.Text "late" ], receipt)) "no queue admission"

                                Expect.isError
                                    (f.host.SendContext(s.id, Source.System "test", [ Part.Text "late" ]))
                                    "no context write"

                                Expect.isError (f.host.CreateSession(settings PermissionMode.Ask)) "no new roots"
                                Expect.isError (f.host.PostGroupMessage(g, "late", GroupDispatch.NoteOnly)) "no post"

                                Expect.throwsT<ObjectDisposedException>
                                    (fun () -> f.host.SetBudget(s.id, Some 1L))
                                    "late budget change is rejected"

                                Expect.isNone (f.store.Session s.id).Value.budget "no budget write"
                                Expect.isNone (f.store.Received(s.id, receipt.id)) "no orphan client receipt"
                                Expect.isFalse (f.store.HasQueued s.id) "no orphan queued input"

                            try
                                do! canceling.Task.WaitAsync within
                                rejected ()
                            finally
                                release.Set()

                            do! shutdown.WaitAsync within
                            rejected ()
                        }

                    testCase "host disposal is idempotent"
                    <| fun () ->
                        use f = fixture id
                        (f.host :> IDisposable).Dispose()
                        (f.host :> IDisposable).Dispose()

                    testCaseTask "permission persistence leaves other Sessions responsive and fences closure"
                    <| fun () ->
                        task {
                            for interrupt in [ false; true ] do
                                use f = fixture id
                                let session = createdIn f (settings PermissionMode.Ask)
                                f.model.Reply(fun _ -> turn "permission" [ call "permission" "run" "make" ])
                                send f session.id "run"
                                do! settle f
                                let prompt = f.store.Tasks session.id |> List.exactlyOne

                                let entered =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                use release = new ManualResetEventSlim()

                                let answering =
                                    Task.Run(fun () ->
                                        f.host.Answer(
                                            prompt.id,
                                            true,
                                            beforeApprove =
                                                (fun () ->
                                                    entered.SetResult()

                                                    if not (release.Wait within) then
                                                        failtest "persistence was not released"

                                                    Error "save failed")
                                        ))

                                let mutable closing: Task option = None

                                try
                                    do! entered.Task.WaitAsync within
                                    let other = Task.Run(fun () -> f.host.CreateSession(settings PermissionMode.Ask))
                                    let! created = other.WaitAsync(TimeSpan.FromSeconds 2.)
                                    Expect.isOk created "another Session does not wait for disk I/O"

                                    let started =
                                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                    let close =
                                        Task.Run(fun () ->
                                            started.SetResult()

                                            if interrupt then
                                                f.host.Interrupt session.id
                                            else
                                                f.host.Close session.id)

                                    closing <- Some close
                                    do! started.Task.WaitAsync within
                                    do! Task.Delay 50

                                    Expect.isFalse
                                        close.IsCompleted
                                        "closure cannot invalidate the permission during save"

                                    Expect.equal
                                        (f.store.Task prompt.id).Value.state
                                        prompt.state
                                        "failed persistence has not approved the task"
                                finally
                                    release.Set()

                                let! answered = answering.WaitAsync within
                                Expect.equal answered (Error "save failed") "the failure stays an expected refusal"

                                for close in Option.toList closing do
                                    do! close.WaitAsync within
                        }

                    testCaseTask "admission failure cannot invalidate a permission while its rules are saving"
                    <| fun () ->
                        task {
                            let targetEntered =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let saving =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            use failTarget = new ManualResetEventSlim()
                            use finishSave = new ManualResetEventSlim()

                            let broken =
                                { tool "broken" ToolKind.Read TimeSpan.Zero (fun _ _ ->
                                      failtest "broken tool cannot run") with
                                    target =
                                        fun _ _ ->
                                            targetEntered.SetResult()

                                            if not (failTarget.Wait within) then
                                                failtest "target was not released"

                                            invalidOp "broken target"
                                }

                            use f =
                                fixture (fun config ->
                                    { config with
                                        toolSnapshot =
                                            fun () ->
                                                { config.toolSnapshot () with
                                                    adapters = (config.toolSnapshot ()).adapters @ [ broken ]
                                                }
                                    })

                            let selected = settings PermissionMode.Ask

                            let session =
                                createdIn
                                    f
                                    { selected with
                                        tools = selected.tools.Add "broken"
                                    }

                            f.model.Reply(fun _ ->
                                turn "admit" [ call "permission" "run" "make"; call "broken" "broken" "{}" ])

                            send f session.id "start"
                            do! targetEntered.Task.WaitAsync within
                            let prompt = f.store.Tasks session.id |> List.exactlyOne

                            let answering =
                                Task.Run(fun () ->
                                    f.host.Answer(
                                        prompt.id,
                                        true,
                                        beforeApprove =
                                            (fun () ->
                                                saving.SetResult()

                                                if not (finishSave.Wait within) then
                                                    failtest "save was not released"

                                                Error "save failed")
                                    ))

                            try
                                do! saving.Task.WaitAsync within
                                failTarget.Set()
                                do! Task.Delay 50

                                let! other =
                                    Task.Run(fun () -> f.host.CreateSession selected).WaitAsync(TimeSpan.FromSeconds 2.)

                                Expect.isOk
                                    other
                                    "admission cleanup does not hold the scheduling gate while waiting for persistence"

                                Expect.equal
                                    (f.store.Task prompt.id).Value.state
                                    prompt.state
                                    "the permission stays valid through persistence"
                            finally
                                failTarget.Set()
                                finishSave.Set()

                            let! answered = answering.WaitAsync within
                            Expect.equal answered (Error "save failed") "persistence failure is returned"
                            do! settle f

                            Expect.equal
                                (f.store.Task prompt.id).Value.state
                                (TaskState.Done Outcome.Cancelled)
                                "cleanup cancels the uncommitted prompt after persistence finishes"
                        }

                    testCaseTask "a background shell returns a handle before later batches and notifies on completion"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let shell =
                                { tool "shell" ToolKind.Shell within (fun _ cancellation ->
                                      task {
                                          entered.SetResult()
                                          do! release.Task.WaitAsync cancellation
                                          return Outcome.Returned [ Part.Text "shell finished" ]
                                      }) with
                                    inlineWait =
                                        fun arguments ->
                                            if arguments = """{"background":true}""" then
                                                TimeSpan.Zero
                                            else
                                                within
                                }

                            let follow =
                                tool "follow" ToolKind.Edit within (fun _ _ ->
                                    Task.FromResult(Outcome.Returned [ Part.Text "follow finished" ]))

                            use f =
                                fixture (fun config ->
                                    { config with
                                        toolSnapshot =
                                            fun () ->
                                                { config.toolSnapshot () with
                                                    adapters = [ shell; follow ]
                                                }
                                    })

                            let session =
                                createdIn
                                    f
                                    { settings PermissionMode.Bypass with
                                        tools = Set.ofList [ "shell"; "follow" ]
                                    }

                            f.model.Reply(fun _ ->
                                turn
                                    "work"
                                    [ call "first" "shell" """{"background":true}"""; call "second" "follow" "{}" ])

                            f.model.Reply(fun _ -> turn "waiting" [])
                            send f session.id "go"

                            let! idle = f.host.WhenStepsIdle within
                            Expect.isTrue idle "both batches answer while the shell is still blocked"
                            do! entered.Task.WaitAsync within

                            let record =
                                f.store.Tasks session.id |> List.find (fun task -> task.callId = "first")

                            Expect.equal record.state TaskState.Running "the shell keeps running"
                            let bodies = f.Bodies session.id

                            Expect.isTrue
                                (hasResult "first" ((=) (TaskReply.Started(record.id, record.output))) bodies)
                                "first call returns a handle"

                            Expect.isTrue
                                (hasResult
                                    "second"
                                    ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "follow finished" ])))
                                    bodies)
                                "the next batch finishes before the shell"

                            f.model.Reply(fun _ -> turn "done" [])
                            release.SetResult()
                            do! settle f

                            Expect.equal
                                (notifications (f.Bodies session.id) |> List.map fst)
                                [ record.id ]
                                "one completion notification"
                        }
                ]
            testList
                "batch scheduling/e2e"
                [
                    batchCase "two reads overlap in one batch" [ [ "first", ToolKind.Read; "second", ToolKind.Read ] ]
                    batchCase "two edits run in order" [ [ "first", ToolKind.Edit ]; [ "second", ToolKind.Edit ] ]
                    batchCase
                        "an edit finishes before an execute starts"
                        [ [ "first", ToolKind.Edit ]; [ "second", ToolKind.External ] ]
                    batchCase
                        "read, read, edit, read uses three batches"
                        [
                            [ "first", ToolKind.Read; "second", ToolKind.Read ]
                            [ "third", ToolKind.Edit ]
                            [ "fourth", ToolKind.Read ]
                        ]

                    testCaseTask "a wide read batch admits controls at capacity and refills a single free waiter"
                    <| fun () ->
                        task {
                            let gate () =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let gates = Array.init 8 (fun _ -> gate ())

                            let prompt =
                                TaskCompletionSource<TaskRecord>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable admitted = 0

                            let read =
                                { tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun args cancellation ->
                                      task {
                                          do! gates[int args].Task.WaitAsync cancellation
                                          return Outcome.Returned [ Part.Text args ]
                                      }) with
                                    inlineWait =
                                        fun _ ->
                                            Interlocked.Increment(&admitted) |> ignore
                                            Timeout.InfiniteTimeSpan
                                }

                            use f =
                                fixture (fun c ->
                                    { c with
                                        maxTasks = 2
                                        toolSnapshot =
                                            fun () ->
                                                { c.toolSnapshot () with
                                                    adapters = [ read ]
                                                }
                                        publish =
                                            fun event ->
                                                c.publish event

                                                match event with
                                                | Event.TaskChanged({ state = TaskState.WaitingForAnswer } as task) ->
                                                    prompt.TrySetResult(task) |> ignore
                                                | _ -> ()
                                    })

                            let s = createdIn f (settings PermissionMode.Bypass)

                            let calls =
                                [
                                    for index in 0 .. gates.Length - 1 -> call (string index) "probe" (string index)
                                    yield call "question" "ask_user" """{"question":"ready?"}"""
                                ]

                            f.model.Reply(fun _ -> turn "" calls)
                            f.model.Reply(fun _ -> turn "done" [])
                            send f s.id "go"

                            try
                                let! question = prompt.Task.WaitAsync within
                                Expect.equal (Volatile.Read(&admitted)) 2 "the control bypasses a full leaf window"
                                gates[1].SetResult()

                                do!
                                    eventually
                                        (fun () -> Volatile.Read(&admitted) = 3)
                                        "one replacement admitted while first is blocked"

                                Expect.isOk (f.host.Respond(question.id, "yes")) "the control is answerable"
                            finally
                                for release in gates do
                                    release.TrySetResult() |> ignore

                            do! settle f

                            let paired =
                                f.Bodies s.id
                                |> List.choose (function
                                    | MessageBody.Result(id, _) -> Some id
                                    | _ -> None)

                            Expect.equal paired (calls |> List.map _.id) "all results commit in original order"
                        }

                    testCaseTask "queued final reads share one inline window with a real slot occupied"
                    <| fun () ->
                        task {
                            let admissions = ConcurrentQueue<int64>()
                            let shortWait = TimeSpan.FromMilliseconds 400.
                            let longWait = TimeSpan.FromMilliseconds 800.

                            let read =
                                { tool "queued_read" ToolKind.Read longWait (fun args _ -> returned args) with
                                    inlineWait =
                                        fun args ->
                                            admissions.Enqueue(Stopwatch.GetTimestamp())
                                            if args = "0" then shortWait else longWait
                                }

                            use f =
                                fixture (fun c ->
                                    { c with
                                        maxTasks = 1
                                        toolSnapshot =
                                            fun () ->
                                                let snapshot = c.toolSnapshot ()

                                                { snapshot with
                                                    adapters = read :: snapshot.adapters
                                                }
                                    })

                            let holder = createdIn f (settings PermissionMode.Bypass)

                            let reader =
                                createdIn
                                    f
                                    { settings PermissionMode.Bypass with
                                        tools = Set.singleton read.spec.name
                                    }

                            f.model.Reply(fun _ -> turn "" [ call "hold" "slow" "{}" ])
                            f.model.Reply(fun _ -> turn "holding" [])
                            send f holder.id "start"
                            let! idle = f.host.WhenStepsIdle within
                            Expect.isTrue idle "the holder returned its background handle"

                            do!
                                eventually
                                    (fun () ->
                                        let _, running, _, _ = f.host.RuntimeMetrics()
                                        running = 1)
                                    "the background task owns the execution slot"

                            let calls = [ for i in 0..7 -> call (string i) read.spec.name (string i) ]
                            f.model.Reply(fun _ -> turn "" calls)
                            f.model.Reply(fun _ -> turn "queued" [])
                            let start = Stopwatch.GetTimestamp()
                            send f reader.id "read"
                            let! idle = f.host.WhenStepsIdle within
                            let elapsed = Stopwatch.GetElapsedTime start
                            Expect.isTrue idle "the batch returned while the holder kept its slot"

                            let times = admissions.ToArray()
                            Expect.hasLength times calls.Length "every leaf was admitted"
                            let tolerance = TimeSpan.FromMilliseconds 10.

                            Expect.isGreaterThanOrEqual
                                (Stopwatch.GetElapsedTime(start, times[1]))
                                (shortWait - tolerance)
                                "the second admission waits for the first inline reply"

                            Expect.isGreaterThanOrEqual
                                (Stopwatch.GetElapsedTime(start, times[2]))
                                (longWait - tolerance)
                                "the second read keeps its own longer deadline"

                            let queued = f.store.Tasks reader.id |> Seq.map (fun t -> t.callId, t) |> Map.ofSeq

                            let results =
                                f.Bodies reader.id
                                |> List.choose (function
                                    | MessageBody.Result(id, reply) -> Some(id, reply)
                                    | _ -> None)

                            let expected =
                                calls
                                |> List.map (fun c ->
                                    let record = queued[c.id]
                                    Expect.equal record.state TaskState.Pending "the slot is still occupied"
                                    c.id, TaskReply.Started(record.id, record.output))

                            Expect.equal results expected "each call returns its own handle in submission order"

                            Expect.isLessThan
                                elapsed
                                (longWait + TimeSpan.FromMilliseconds 400.)
                                "the batch returns within one long inline wait plus scheduling tolerance"
                        }

                    testCaseTask "interrupt skips later batches and pairs every call"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let edit =
                                tool "edit" ToolKind.Edit within (fun _ cancellation ->
                                    task {
                                        entered.SetResult()
                                        do! release.Task.WaitAsync cancellation
                                        return Outcome.Returned [ Part.Text "done" ]
                                    })

                            use f =
                                fixture (fun config ->
                                    { config with
                                        toolSnapshot =
                                            fun () ->
                                                { config.toolSnapshot () with
                                                    adapters = edit :: (config.toolSnapshot ()).adapters
                                                }
                                    })

                            let s =
                                createdIn
                                    f
                                    { settings PermissionMode.Bypass with
                                        tools = Set.ofList [ "edit"; "run" ]
                                    }

                            f.model.Reply(fun _ -> turn "work" [ call "first" "edit" "{}"; call "second" "run" "ok" ])
                            send f s.id "go"
                            do! entered.Task.WaitAsync within
                            f.host.Interrupt s.id
                            let! idle = f.host.WhenStepsIdle within
                            Expect.isTrue idle "interrupt ends the batch wait"

                            let tasks = f.store.Tasks s.id
                            Expect.hasLength tasks 1 "only the first call was admitted"
                            let running = tasks.Head
                            Expect.equal running.state TaskState.Running "the started task continues in the background"

                            let tail = f.Bodies s.id |> List.skip 2

                            Expect.equal
                                tail
                                [
                                    MessageBody.Result("first", TaskReply.Started(running.id, running.output))
                                    MessageBody.Result("second", TaskReply.Finished Outcome.Cancelled)
                                    MessageBody.Notice "Interrupted."
                                ]
                                "the turn has one ordered result per call before the interruption notice"

                            f.model.Reply(fun _ -> turn "done" [])
                            release.SetResult()
                            do! settle f

                            Expect.equal
                                (notifications (f.Bodies s.id) |> List.map fst)
                                [ running.id ]
                                "the interrupted task reports its completion"
                        }
                ]
            testList
                "busy/e2e"
                [
                    testCaseTask "an active model step keeps the host busy without a task"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
                            Expect.isFalse (f.host.Busy()) "an empty host is idle"
                            f.model.Block()
                            send f s.id "block a step"
                            do! eventually (fun () -> not f.model.Requests.IsEmpty) "the model step started"
                            Expect.isEmpty (f.store.Tasks s.id) "the step has not called any tools"
                            Expect.isTrue (f.host.Busy()) "the active step keeps the host busy"
                            f.host.Interrupt s.id
                            do! settle f
                            Expect.isFalse (f.host.Busy()) "interruption ends the step"
                        }
                ]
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
                                        instructions = fun _ _ -> instructions.Value
                                    })

                            let defaults = settings PermissionMode.Ask
                            let first = createdIn f defaults

                            let sendAndWait id =
                                f.model.Reply(fun _ -> turn "done" [])
                                send f id "go"
                                settle f

                            do! sendAndWait first.id
                            instructions.Value <- "updated"
                            do! sendAndWait first.id

                            Expect.equal
                                (f.model.Requests |> List.last |> _.instructions)
                                "original"
                                "the prefix stays frozen"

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
                            let s = createdIn f (settings PermissionMode.Ask)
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
                            let s = createdIn f (settings PermissionMode.Ask)
                            f.model.Reply(fun _ -> turn "probing" [ call "c1" "probe" "a" ])
                            f.model.Reply(fun _ -> turn "done" [])
                            send f s.id "go"
                            do! settle f

                            let bodies = f.Bodies s.id

                            Expect.isTrue
                                (hasResult
                                    "c1"
                                    ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "probed a" ])))
                                    bodies)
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
                            let s = createdIn f (settings PermissionMode.Ask)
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

                            Expect.stringContains
                                (partsText (snd notes.Head))
                                "slow done"
                                "notification carries the result"
                        }

                    testCaseTask "stopping a background task reports an unknown result"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
                            f.model.Reply(fun _ -> turn "starting" [ call "c1" "slow" "" ])
                            f.model.Reply(fun _ -> turn "running" [])
                            f.model.Reply(fun _ -> turn "noted the stop" [])
                            send f s.id "go"

                            do!
                                eventually
                                    (fun () -> lastText (List.rev (f.Bodies s.id)) = Some "running")
                                    "task running"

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

                    testCaseTask "an undecided command parks and returns its approved outcome as the original result"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
                            f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "make" ])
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
                            Expect.equal f.model.Requests.Length 1 "the permission prompt parks the model loop"
                            Expect.isFalse (f.host.IsStepping s.id) "the host released the model step"
                            Expect.isEmpty (notifications (f.Bodies s.id)) "no background notification while parked"

                            let failure =
                                f.host.Answer(
                                    prompt.id,
                                    true,
                                    beforeApprove = (fun () -> Error "Could not save the rule.")
                                )

                            Expect.equal
                                failure
                                (Error "Could not save the rule.")
                                "approval reports the persistence failure"

                            Expect.equal
                                (f.store.Task prompt.id).Value.state
                                waiting
                                "failed save leaves the prompt open"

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
                            let s = createdIn f (settings PermissionMode.Ask)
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
                            let s = createdIn f (settings PermissionMode.Ask)
                            f.model.Reply(fun _ -> turn "running" [ call "c1" "run" "rm -rf x" ])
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
                                    "denial wakes the model"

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
                                                 Verdict.Block),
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
                                (TaskState.WaitingForPermission s.settings.directory)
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
                                    MessageBody.Result(
                                        "ok",
                                        TaskReply.Finished(Outcome.Returned [ Part.Text "ran make" ])
                                    )
                                    MessageBody.Result(
                                        "no",
                                        TaskReply.Finished(Outcome.Denied "The user denied this call.")
                                    )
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
                                        Task.FromException<Result<Verdict * Usage, string>>(
                                            IOException "classifier failed"
                                        )
                                    else
                                        slow.Task

                                use f =
                                    fixture (fun config ->
                                        { config with
                                            classifier = Some classify
                                            classifierTimeout = TimeSpan.FromMilliseconds 25.
                                        })

                                let session = createdIn f (settings PermissionMode.Auto)
                                f.model.Reply(fun _ -> turn "" [ call "guarded" "run" "make" ])
                                send f session.id "build"

                                try
                                    do!
                                        eventually
                                            (fun () ->
                                                f.store.Tasks session.id
                                                |> List.exists (fun task ->
                                                    task.state =
                                                        TaskState.WaitingForPermission session.settings.directory))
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
                            let s = createdIn f (settings PermissionMode.Ask)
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

                            Expect.equal
                                (lastText (List.rev (f.Bodies s.id)))
                                (Some "answer")
                                "a new message starts a step"
                        }

                    testCaseTask "the derived state follows the loop, prompts, and closing"
                    <| fun () ->
                        task {
                            use f = fixture id

                            let s =
                                match f.host.CreateSession(settings PermissionMode.Ask, id = SessionId "picked") with
                                | Ok session -> session
                                | Error message -> failtest message

                            Expect.equal s.id (SessionId "picked") "a chosen ID is used"
                            Expect.equal (f.host.State s.id) (Some SessionState.Idle) "new Session is idle"
                            f.model.Block()
                            send f s.id "think"
                            do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                            Expect.equal (f.host.State s.id) (Some SessionState.Running) "running while the step runs"
                            f.host.Interrupt s.id
                            do! settle f
                            f.model.Reply(fun _ -> turn "run it" [ call "c1" "run" "make" ])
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

                    testCaseTask "compaction keeps summaries and usage scoped to each Session"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let first = createdIn f (settings PermissionMode.Ask)
                            let second = createdIn f (settings PermissionMode.Ask)

                            for session, text in [ first, "first"; second, "second" ] do
                                f.model.Reply(fun _ -> turn (text + " answer") [])
                                send f session.id (text + " question")
                                do! settle f

                            let initialSpend = (f.store.Session second.id).Value.spent
                            f.model.Reply(fun _ -> turn "first summary" [])
                            Expect.isOk (f.host.Compact first.id) "first compaction starts"
                            do! settle f

                            Expect.equal
                                (f.store.Session second.id).Value.spent
                                initialSpend
                                "another Session is not charged"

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

                    testCaseTask "explicit compaction summarizes the path and refuses while busy"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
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
                            let root = createdIn f (settings PermissionMode.Ask)
                            let child = childOf f root
                            let sibling = childOf f root
                            let tree = [ root; child; sibling ]

                            let prompts =
                                [
                                    for session in [ root; sibling ] do
                                        let question = call "q" "ask_user" """{"question":"Ready?"}"""
                                        let now = DateTimeOffset.UtcNow

                                        let issued =
                                            f.store.Append(
                                                session.id,
                                                MessageBody.Assistant(turn "waiting" [ question ]),
                                                now
                                            )

                                        let waiting =
                                            f.store.CreateTask(
                                                session.id,
                                                question,
                                                TaskState.WaitingForAnswer,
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
                                Expect.equal (f.host.State session.id) (Some SessionState.Closed) "closed"

                                Expect.isError
                                    (f.host.Send(session.id, [ Part.Text "late" ]))
                                    "closed Sessions refuse input"
                        }

                    for asChild in [ false; true ] do
                        testCaseTask
                            $"task_stop only controls the caller and its private children (child caller=%b{asChild})"
                        <| fun () ->
                            task {
                                use f = fixture id
                                let root = createdIn f (settings PermissionMode.Ask)
                                let caller = if asChild then childOf f root else root
                                let sibling = childOf f root
                                let anotherRoot = createdIn f root.settings

                                let foreign =
                                    f.store.CreateSession(root.settings, None, None, DateTimeOffset.UtcNow)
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
                                            TaskState.WaitingForPermission owner.settings.directory,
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
                                                mode = PermissionMode.Ask
                                            }
                                    }
                            )
                            |> ignore

                            release.SetResult()
                            do! settle f

                            let pending = f.store.Tasks s.id |> List.exactlyOne

                            Expect.equal
                                pending.state
                                (TaskState.WaitingForPermission s.settings.directory)
                                "the new permission mode asks"

                            Expect.isNone pending.startedAt "the adapter did not start"
                        }

                    testCaseTask "rate limits that did not start are retried with notice"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)

                            f.model.Fail
                                {
                                    kind = ProviderErrorKind.RateLimit
                                    message = "slow down"
                                    started = false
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
                            let s = createdIn f (settings PermissionMode.Ask)

                            f.model.Fail
                                {
                                    kind = ProviderErrorKind.Unavailable
                                    message = "dropped mid-stream"
                                    started = true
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
                                        contextWindow = (fun _ -> 960L)
                                        reservedOutput = fun _ -> 0L
                                    })

                            let s = createdIn f (settings PermissionMode.Ask)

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
                                |> Seq.unfold (fun head ->
                                    head |> Option.map (fun id -> records[id].body, records[id].parent))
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

                    testCaseTask "deletion refuses an open subtree and waits for cancelled work before removing files"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let ended =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let cleared = ConcurrentQueue<SessionId>()

                            let adapter =
                                { tool "slow" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ _ -> returned "unused") with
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
                                fixture (fun config ->
                                    { config with
                                        toolSnapshot =
                                            fun () ->
                                                { config.toolSnapshot () with
                                                    adapters = [ adapter ]
                                                }
                                        onSessionCleared = cleared.Enqueue
                                    })

                            let root = createdIn f (settings PermissionMode.Ask)
                            let child = childOf f root
                            let unrelated = createdIn f (settings PermissionMode.Ask)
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
                            let! deleted = f.host.Delete(root.id, true)
                            Expect.equal deleted (Ok [ root.id; child.id ]) "forced subtree deletion"
                            Expect.isTrue ended.Task.IsCompletedSuccessfully "work exits before deletion returns"

                            for id in [ root.id; child.id ] do
                                Expect.isNone (f.store.Session id) "record removed"
                                Expect.isEmpty (f.store.Tasks id) "tasks removed"
                                Expect.isEmpty (f.store.Log id) "history removed"
                                Expect.equal (f.host.SessionMetrics id) (0, 0) "live counters cleared"

                                Expect.isFalse
                                    (Directory.Exists(f.store.SessionDirectory id))
                                    "files removed after final writes"

                                Expect.contains cleared id "Session cleanup callback ran"

                            Expect.isSome (f.store.Session unrelated.id) "unrelated Session remains open"
                        }

                    testCase "default Plan adapters are read-only and custom Edit adapters stay hidden"
                    <| fun () ->
                        use f = fixture id

                        let catalog = ToolCatalog(f.config)

                        let root = createdIn f (settings PermissionMode.Plan)
                        let names = catalog.Adapters root |> Map.keys |> Seq.toList
                        Expect.isFalse (List.contains "fixture_edit" names) "Plan filters explicit Edit adapters"
                        Expect.contains names "run" "hosts can expose approval-gated tools explicitly"

                    testCaseTask "interrupting inline delegation discards an acquired worktree"
                    <| fun () ->
                        task {
                            let preparing =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            use f =
                                fixtureWithStore (fun store config ->
                                    { config with
                                        discardWorktree =
                                            fun wt ->
                                                store.MarkUnclaimedWorktreeForReclaim(wt.id, config.clock ())
                                                |> Result.map (fun () ->
                                                    Expect.isTrue
                                                        (store.RemoveReclaimedWorktree wt.id)
                                                        "registration reclaimed")
                                        acquireWorktree =
                                            fun child repo token ->
                                                preparing.SetResult()
                                                release.Task.WaitAsync(within).GetAwaiter().GetResult()
                                                acquireWorktree store child repo token
                                    })

                            let root = createdIn f (settings PermissionMode.Ask)

                            f.model.Reply(fun _ ->
                                turn
                                    "delegating"
                                    [ call "spawn" "agent_spawn" """{"prompt":"work","workspace":"worktree"}""" ])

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

                            Expect.isEmpty
                                (f.store.Descendants root.id)
                                "the stale writable delegation creates no child"

                            let attempt = f.store.Tasks root.id |> List.exactlyOne

                            match attempt.state with
                            | TaskState.Done(Outcome.Failed reason) ->
                                Expect.stringContains reason "cancelled" "reports cancellation"

                                Expect.isEmpty (f.store.ListWorktrees()) "stale delegation releases its new worktree"
                            | state -> failtestf "Unexpected spawn state %O" state
                        }

                    testCase "rewind refuses an outdated active head"
                    <| fun () ->
                        use f = fixture id
                        let root = createdIn f (settings PermissionMode.Ask)

                        let newer =
                            f.store.Append(root.id, MessageBody.Notice "newer", DateTimeOffset.UtcNow)

                        Expect.isError
                            (f.host.Rewind(root.id, None, expectedHead = root.head))
                            "a stale decision cannot detach a newer head"

                        Expect.equal
                            (f.store.Session root.id).Value.head
                            (Some newer.message.id)
                            "the newer head remains"

                    testCaseTask "delegation refuses to create a child after its parent is marked closed"
                    <| fun () ->
                        task {
                            let preparing =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            use f =
                                fixtureWithStore (fun store config ->
                                    { config with
                                        discardWorktree =
                                            fun wt ->
                                                store.MarkUnclaimedWorktreeForReclaim(wt.id, config.clock ())
                                                |> Result.map (fun () ->
                                                    Expect.isTrue
                                                        (store.RemoveReclaimedWorktree wt.id)
                                                        "registration reclaimed")
                                        acquireWorktree =
                                            fun child repo token ->
                                                preparing.SetResult()
                                                release.Task.WaitAsync(within).GetAwaiter().GetResult()
                                                acquireWorktree store child repo token
                                    })

                            let root = createdIn f (settings PermissionMode.Ask)

                            f.model.Reply(fun _ ->
                                turn
                                    "delegating"
                                    [ call "spawn" "agent_spawn" """{"prompt":"work","workspace":"worktree"}""" ])

                            send f root.id "delegate"

                            try
                                do! preparing.Task.WaitAsync within
                                // Pause between marking the parent closed and delivering close cancellation.
                                f.store.CloseSessions([ root.id ], DateTimeOffset.UtcNow) |> ignore
                            finally
                                release.TrySetResult() |> ignore

                            do! settle f
                            Expect.isEmpty (f.store.Descendants root.id) "no child was created under a closed parent"
                            let task = f.store.Tasks root.id |> List.exactlyOne

                            match task.state with
                            | TaskState.Done(Outcome.Failed reason) ->
                                Expect.stringContains reason "The Session is closed." "closed refusal"
                            | state -> failtestf "Unexpected spawn state %O" state
                        }

                    testCaseTask "final deletion rechecks the subtree after the initial idle wait"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let root = createdIn f (settings PermissionMode.Ask)
                            f.host.Close root.id

                            let! deletion =
                                f.host.Delete(
                                    root.id,
                                    false,
                                    finalizeDeletion =
                                        (fun _ remove ->
                                            f.store.UpdateSession(root.id, fun old -> { old with closed = false })
                                            |> ignore

                                            childOf f root |> ignore
                                            remove ())
                                )

                            Expect.equal deletion (Error DeleteSessionError.Stopping) "new open work blocks row removal"
                            Expect.isSome (f.store.Session root.id) "the parent row is preserved"
                            Expect.hasLength (f.store.Descendants root.id) 1 "the new child row is preserved"
                        }

                    testCaseTask "four child agents finish with only two leaf slots"
                    <| fun () ->
                        task {
                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let leaf =
                                tool "probe" ToolKind.Read Timeout.InfiniteTimeSpan (fun _ cancellation ->
                                    task {
                                        do! release.Task.WaitAsync cancellation
                                        return Outcome.Returned [ Part.Text "leaf completed" ]
                                    })

                            let delegated =
                                [
                                    for index in 1..4 ->
                                        call (string index) "agent_spawn" """{"prompt":"run the leaf tool"}"""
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

                            let root = createdIn f (settings PermissionMode.Ask)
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
                                    Expect.equal
                                        (f.host.SessionMetrics child.id)
                                        (1, 0)
                                        "each active child took one step"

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

                                Expect.equal
                                    (lastText (List.rev (f.Bodies child.id)))
                                    (Some "child completed")
                                    "child finished"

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
                            let s = createdIn f (settings PermissionMode.Ask)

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
                                (MessageBody.Input(
                                    Source.Peer(PeerOrigin.Session child.id),
                                    [ Part.Text "found it in child" ]
                                ))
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

                            let s = createdIn f (settings PermissionMode.Ask)

                            f.model.Reply(fun _ ->
                                turn
                                    "asking"
                                    [ call "q1" "ask_user" """{"question":"Which file?","options":["a","b"]}""" ])

                            f.model.Reply(fun _ -> turn "using b" [])
                            send f s.id "pick one"

                            do!
                                eventually
                                    (fun () ->
                                        match f.host.State s.id with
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
                                let cleared = ConcurrentQueue<SessionId>()

                                use f =
                                    fixture (fun config ->
                                        { config with
                                            onSessionCleared = cleared.Enqueue
                                        })

                                let root = createdIn f (settings PermissionMode.Ask)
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
                                    | None -> call "branch" "agent_spawn" """{"prompt":"work"}"""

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
                                        | MessageBody.Input(Source.Peer(PeerOrigin.Session parent), _) when
                                            parent = root.id
                                            ->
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

                                f.store.Queue(
                                    root.id,
                                    MessageBody.Input(Source.User, [ Part.Text "queued branch input" ]),
                                    now
                                )
                                |> ignore

                                try
                                    Expect.isOk (f.host.Rewind(root.id, Some kept)) "rewind succeeds with active child"
                                    Expect.isTrue childToken.IsCancellationRequested "the abandoned child loop stops"

                                    Expect.isTrue
                                        (f.store.Session abandoned.id).Value.closed
                                        "abandoned child is closed"

                                    Expect.isFalse (f.store.Session retained.id).Value.closed "kept child stays open"
                                    Expect.isFalse (f.store.HasQueued root.id) "queued branch input was detached"
                                finally
                                    finish.TrySetResult() |> ignore

                                do! settle f

                                Expect.equal
                                    (f.store.Session root.id).Value.head
                                    (Some kept)
                                    "late completion leaves the parent head unchanged"

                                Expect.isFalse
                                    (f.store.HasQueued root.id)
                                    "late completion did not queue another report"

                                Expect.hasLength f.model.Requests 4 "no stale wake starts a model step"

                                Expect.sequenceEqual
                                    cleared
                                    [ root.id; abandoned.id ]
                                    "rewind clears the root and abandoned child"

                                f.host.Close root.id

                                Expect.sequenceEqual
                                    cleared
                                    [ root.id; abandoned.id; root.id; retained.id ]
                                    "close clears the root and remaining child"
                        }

                    testCaseTask "rewind refuses a suspended turn and cancels abandoned tasks across a summary"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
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
                            send f s.id "rewind this input"
                            let! parked = f.host.WhenStepsIdle within
                            Expect.isTrue parked "the tool turn parks with background tasks running"
                            Expect.equal f.model.Requests.Length 4 "the question parks the fourth request"
                            Expect.isFalse (f.host.IsStepping s.id) "the turn is parked"

                            Expect.isTrue
                                (f.host.PreviewRequest(s.id).Value.suspended)
                                "preview identifies the parked tool turn"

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

                            Expect.equal
                                abandoned.state
                                TaskState.Running
                                "interrupt leaves the background task running"

                            Expect.equal
                                waiting.state
                                (TaskState.Done Outcome.Cancelled)
                                "interrupt settles the question"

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

                            Expect.equal
                                (f.store.Task kept.id).Value.state
                                TaskState.Running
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
                            let mutable committedObservation = false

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

                            let probe = tool "probe" ToolKind.Read TimeSpan.Zero run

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

                            let s = createdIn f (settings PermissionMode.Ask)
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

                            let abandoned = childOf f s

                            f.store.QueueFromAgent(
                                abandoned.id,
                                pending.turn,
                                s.id,
                                "abandoned child",
                                DateTimeOffset.UtcNow
                            )
                            |> ignore

                            f.store.AttachQueued abandoned.id |> ignore
                            let mutable deletion: Task<Result<SessionId list, DeleteSessionError>> option = None

                            let rewinding = Task.Run(fun () -> f.host.Rewind(s.id, None))

                            try
                                do! cancelling.Task.WaitAsync within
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

                                Expect.isSome
                                    (f.store.Session abandoned.id)
                                    "closed child rows remain available to stopClosed"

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

                            for deleting in Option.toList deletion do
                                let! deleted = deleting.WaitAsync within
                                Expect.isOk deleted "deletion resumes after stopClosed"

                            do! settle f

                            Expect.isFalse
                                committedObservation
                                "the abandoned running tool cannot restore an observation"
                        }

                    testCaseTask "disabling host commands while an approval waits prevents adapter dispatch"
                    <| fun () ->
                        task {
                            let mutable enabled = true

                            let shell =
                                { tool "run" ToolKind.Shell TimeSpan.Zero (fun _ _ -> failtest "disabled adapter ran") with
                                    target = fun _ args -> Ok(Target.Command(CommandScope.Unsandboxed, args))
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

                            let root = createdIn f (settings PermissionMode.Ask)
                            f.model.Reply(fun _ -> turn "review" [ call "pending" "run" "pwd" ])
                            f.model.Reply(fun _ -> turn "done" [])
                            send f root.id "inspect the working directory"
                            do! settle f
                            let prompt = f.store.Tasks root.id |> List.exactlyOne

                            Expect.equal
                                prompt.state
                                (TaskState.WaitingForPermission root.settings.directory)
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

                            for mode in
                                [
                                    PermissionMode.Ask
                                    PermissionMode.Auto
                                    PermissionMode.Plan
                                    PermissionMode.Bypass
                                ] do
                                let current =
                                    { root with
                                        settings = { root.settings with mode = mode }
                                    }

                                let! decision, usage, _ =
                                    HostTools.decide
                                        f.store
                                        f.config
                                        (Some classifier)
                                        (fun _ -> failtest "no charge expected")
                                        ignore
                                        current
                                        (call "new" "run" "pwd")
                                        Map.empty
                                        (Some(ToolKind.Shell, Some shell))
                                        CancellationToken.None

                                Expect.equal
                                    decision
                                    (Decision.Deny HostTools.hostScopeDisabledReason)
                                    "disabled even before admission"

                                Expect.isNone usage "no classifier call"
                        }

                    testCaseTask "a child refuses privileged command targets before classification in every mode"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let parent = createdIn f (settings PermissionMode.Ask)
                            let child = childOf f parent

                            let classifier: Classifier =
                                fun _ _ -> failtest "child targets must be refused immediately"

                            let call = call "a" "run" "pwd"

                            for mode in
                                [
                                    PermissionMode.Plan
                                    PermissionMode.Ask
                                    PermissionMode.Auto
                                    PermissionMode.Bypass
                                ] do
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
                                            { tool "run" ToolKind.Shell TimeSpan.Zero (fun _ _ ->
                                                  failtest "child cannot run") with
                                                target = fun _ arguments -> Ok(Target.Command(scope, arguments))
                                            }

                                        let! decision, usage, _ =
                                            HostTools.decide
                                                f.store
                                                f.config
                                                (Some classifier)
                                                (fun _ -> failtest "no charge expected")
                                                ignore
                                                child
                                                call
                                                Map.empty
                                                (Some(ToolKind.Shell, Some shell))
                                                CancellationToken.None

                                        match decision with
                                        | Decision.Deny _ -> ()
                                        | other -> failtestf "unexpected %O for %O in %O" other scope mode

                                        Expect.isNone usage "no classifier usage"
                        }

                    testCaseTask "Auto mode asks for oversized arguments or commands without invoking the classifier"
                    <| fun () ->
                        task {
                            let long = String('x', 4_097)

                            let classifier: Classifier =
                                fun _ _ -> failtest "oversized actions must never reach the classifier"

                            let run =
                                { tool "run" ToolKind.External TimeSpan.Zero (fun _ _ ->
                                      failtest "oversized actions require approval") with
                                    target =
                                        fun _ arguments ->
                                            Ok(
                                                Target.Command(
                                                    CommandScope.OfflineSandbox,
                                                    if arguments = "short" then long else "short"
                                                )
                                            )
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
                                    {
                                        settings = s.settings
                                        userMessages = []
                                        call = call "a" "run" long
                                        subject =
                                            {
                                                kind = ToolKind.External
                                                tool = "run"
                                                target = Target.Command(CommandScope.OfflineSandbox, "short")
                                            }
                                    }
                                    CancellationToken.None

                            Expect.equal
                                rejected
                                (Error "The action is too large for automatic classification.")
                                "refusal"
                        }

                    testCaseTask
                        "Auto classification preserves the entire action at the size limit and uses the review effort"
                    <| fun () ->
                        task {
                            let requestCommand = String('c', 4_095) + "!"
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

                                                Expect.stringContains
                                                    text
                                                    ("Network-enabled command: " + requestCommand)
                                                    "complete command"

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
                                            { settings PermissionMode.Auto with
                                                effort = Some "high"
                                            }
                                        userMessages = [ String('x', 200_000) ]
                                        call = call "call" "shell" requestArguments
                                        subject =
                                            {
                                                kind = ToolKind.External
                                                tool = "shell"
                                                target = Target.Command(CommandScope.NetworkSandbox, requestCommand)
                                            }
                                    }
                                    CancellationToken.None

                            Expect.equal
                                answer
                                (Ok(Verdict.Allow, (turn "ALLOW" []).usage))
                                "classifier verdict and usage"
                        }

                    testCaseTask
                        "host-scope classification requires a complete exact verdict and warns in trusted instructions"
                    <| fun () ->
                        task {
                            let request =
                                {
                                    settings = settings PermissionMode.Auto
                                    userMessages = [ "Inspect the project" ]
                                    call =
                                        call
                                            "a"
                                            "shell"
                                            """{"command":"pwd","description":"model-authored justification"}"""
                                    subject =
                                        {
                                            kind = ToolKind.Shell
                                            tool = "shell"
                                            target = Target.Command(CommandScope.Unsandboxed, "pwd")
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

                                let! verdict = AutoClassifier.ofModel model request CancellationToken.None
                                Expect.equal verdict (Ok(expected, reply.usage)) "verdict"
                        }

                    testCaseTask "all classifier scopes block truncated and tool-bearing ALLOW replies"
                    <| fun () ->
                        task {
                            for target in
                                [
                                    Target.Command(CommandScope.NetworkSandbox, "curl example.test")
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
                                            settings = settings PermissionMode.Auto
                                            userMessages = [ "inspect" ]
                                            call = call "review" "probe" "{}"
                                            subject =
                                                {
                                                    kind = ToolKind.Read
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

                            Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the question never opened"
                        }

                    testCaseTask "ask_user without a question fails at once"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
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
                            let s = createdIn f (settings PermissionMode.Ask)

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
                                    "agent_spawn",
                                    """{"prompt":"go","tools":{}}""",
                                    "'tools' must be an array of strings."
                                    "agent_spawn",
                                    """{"prompt":"go","tools":["read",null]}""",
                                    "'tools' must be an array of strings."
                                    "agent_spawn",
                                    """{"prompt":"go","tools":[5]}""",
                                    "'tools' must be an array of strings."
                                    "agent_spawn", """{"prompt":"go","workdir":null}""", "invalid field 'workdir'."
                                    "agent_spawn", """{"prompt":"go","workdir":" "}""", "invalid field 'workdir'."
                                    "agent_spawn",
                                    """{"prompt":"go","workdir":"x\u0000y"}""",
                                    "invalid field 'workdir'."
                                    "agent_spawn", """{"prompt":"go","wait":null}""", "wait must be a boolean."
                                    "agent_spawn", """{"prompt":"go","auto_close":1}""", "auto_close must be a boolean."
                                    "agent_send",
                                    """{"session":"s","message":"go","wait":"true"}""",
                                    "wait must be a boolean."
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
                            let s = createdIn f (settings PermissionMode.Ask)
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

                            Expect.isEmpty
                                (Directory.GetFiles(
                                    Path.Combine(f.store.SessionDirectory s.id, "results"),
                                    "*.galatea.tmp"
                                ))
                                "the saved result leaves no temporary file"
                        }

                    testCaseTask "a spent budget stops further steps with a notice"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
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
                            let s = createdIn f (settings PermissionMode.Ask)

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
                            let s = createdIn f (settings PermissionMode.Ask)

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
            testList
                "integration"
                [
                    testCaseTask "idle waits handle zero and expiring budgets and can wait again"
                    <| fun () ->
                        task {
                            use f = fixture id
                            let s = createdIn f (settings PermissionMode.Ask)
                            let! idleBefore = f.host.WhenIdle TimeSpan.Zero
                            Expect.isTrue idleBefore "a zero timeout checks an idle host"

                            f.model.Block()
                            send f s.id "block a step"
                            do! eventually (fun () -> not f.model.Requests.IsEmpty) "the model step started"

                            for timeout in
                                [
                                    TimeSpan.Zero
                                    TimeSpan.FromTicks(-1L)
                                    TimeSpan.FromTicks(1L)
                                    TimeSpan.FromMilliseconds 10.
                                ] do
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

                    testCaseTask "startup settles interrupted tasks across Sessions without replay"
                    <| fun () ->
                        task {
                            let directory =
                                Path.Combine(Path.GetTempPath(), "galatea-recovery-" + Guid.NewGuid().ToString("N"))

                            try
                                let started, waiting, pending, sessions =
                                    use store = Store.Open directory

                                    let create () =
                                        store.CreateSession(
                                            settings PermissionMode.Ask,
                                            None,
                                            None,
                                            DateTimeOffset.UtcNow
                                        )
                                        |> Result.defaultWith failtest

                                    let first, second = create (), create ()
                                    let running = call "running" "shell" "{}"
                                    let permission = call "permission" "shell" "{}"
                                    let queued = call "queued" "shell" "{}"
                                    let now = DateTimeOffset.UtcNow

                                    let firstTurn =
                                        store.Append(
                                            first.id,
                                            MessageBody.Assistant(turn "go" [ running; permission ]),
                                            now
                                        )

                                    let secondTurn =
                                        store.Append(second.id, MessageBody.Assistant(turn "go" [ queued ]), now)

                                    let started =
                                        store.CreateTask(first.id, running, TaskState.Running, firstTurn.message.id)

                                    let waiting =
                                        store.CreateTask(
                                            first.id,
                                            permission,
                                            TaskState.WaitingForPermission(Some directory),
                                            firstTurn.message.id
                                        )

                                    let pending =
                                        store.CreateTask(second.id, queued, TaskState.Pending, secondTurn.message.id)

                                    started, waiting, pending, [ first.id; second.id ]

                                let fake = FakeModel()

                                let adapter =
                                    tool "shell" ToolKind.External within (fun _ _ ->
                                        failtest "recovery replayed a tool")

                                let snapshot () =
                                    use store = Store.Open directory
                                    let config = HostConfig.defaults store (fun _ -> fake.Adapter) [ adapter ]
                                    use host = new Host(store, config)
                                    Expect.isFalse (host.Busy()) "startup returns with interrupted work settled"

                                    let read (task: TaskRecord) =
                                        store.Task task.id |> Option.get |> _.state

                                    Expect.equal
                                        (read started)
                                        (TaskState.Done(Outcome.Unknown Recovery.interrupted))
                                        "running effect"

                                    Expect.equal
                                        (read waiting)
                                        (TaskState.Done Outcome.Cancelled)
                                        "waiting for permission"

                                    Expect.equal (read pending) (TaskState.Done Outcome.Cancelled) "pending effect"
                                    sessions |> List.map store.Path

                                let paths = snapshot ()
                                Expect.equal (snapshot ()) paths "the next startup does not add another result"
                                Expect.isEmpty fake.Requests "startup does not replay model requests"
                            finally
                                if Directory.Exists directory then
                                    Directory.Delete(directory, true)
                        }
                ]
        ]
