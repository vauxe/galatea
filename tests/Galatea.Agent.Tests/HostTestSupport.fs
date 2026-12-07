module internal Galatea.Agent.HostTestSupport

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.TestSupport

let within = TimeSpan.FromSeconds 10.

let permissionPrompt =
    function
    | Event.TaskChanged({
                            state = TaskState.Active(ActiveTaskState.WaitingForPermission _)
                        } as task) -> Some task
    | _ -> None

let settings mode =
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

let turn text calls =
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

let call id name arguments =
    {
        id = id
        name = name
        arguments = arguments
    }

/// A scripted model: each request is answered by the next responder, which sees the request.
type FakeModel() =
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

let toolWait (wait: TimeSpan) =
    if wait = TimeSpan.Zero then
        ToolInlineWait.Background
    elif wait = Timeout.InfiniteTimeSpan then
        ToolInlineWait.Infinite
    else
        ToolInlineWait.milliseconds (uint32 wait.TotalMilliseconds)

let tool name kind inlineWait (run: string -> CancellationToken -> Task<Outcome>) =
    {
        spec =
            {
                name = name
                description = name
                schema = "{}"
            }
        source = ToolSource.Local "Test adapter"
        kind = kind
        inlineWait = fun _ -> toolWait inlineWait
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

let returned text =
    Task.FromResult(Outcome.Returned [ Part.Text text ])

[<NoEquality; NoComparison>]
type Fixture =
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

let fixtureWithStore (change: Store -> HostConfig -> HostConfig) =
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
        host = Host.Start(store, config)
        config = config
        model = model
        events = events
        release = release
    }

let fixture change = fixtureWithStore (fun _ -> change)

let acquireWorktree (store: Store) (SessionId child) repo (checkout: WorktreeCheckout option) _ =
    let now = DateTimeOffset.UtcNow

    let wt: WorktreeRef =
        {
            id = child
            repoRoot = repo
            path = Path.Combine(store.Directory + "-worktrees", child)
            baseCommit = "base"
        }

    (match checkout with
     | Some lease -> lease.Register(wt, now)
     | None -> store.RegisterWorktree(wt, None, now))
    |> Result.bind (fun () -> store.ActivateWorktree(wt.id, now))
    |> Result.map (fun () -> wt)
    |> Task.FromResult

let createdIn (f: Fixture) settings =
    match f.host.CreateSession(f.store, settings) with
    | Ok session -> session
    | Error message -> failtest message

let childOf (f: Fixture) (parent: Session) =
    let origin =
        (f.store.Session parent.id).Value.head
        |> Option.defaultWith (fun () ->
            f.store.Append(parent.id, MessageBody.Notice "delegate", DateTimeOffset.UtcNow).message.id)

    f.store.CreateSession(
        { parent.settings with
            workspace = Workspace.Dir("/work", WorkspaceAccess.ReadOnly)
        },
        SessionLineage.Child(parent.id, origin),
        None,
        DateTimeOffset.UtcNow
    )
    |> Result.defaultWith failtest

/// Polls until accepted steps, their publications, and approved calls drain, leaving only background work or
/// user prompts.
let whenStepsIdle (host: Host) (store: Store) (timeout: TimeSpan) =
    let runtime = host.Runtime

    let parked (id, turn: SuspendedTurn) =
        let unfinished = store.UnfinishedTasks id

        let running task =
            (runtime.PromptNotification task).IsSome
            || unfinished
               |> List.exists (fun active -> active.id = task && not (ActiveTaskState.isWaiting active.state))

        let pending =
            turn.replies
            |> List.exists (function
                | _, CallReply.Waiting(task, _, _) -> running task
                | _ -> false)

        not pending
        && (turn.settled.Task.IsCompleted
            || unfinished |> List.exists (_.state >> ActiveTaskState.isWaiting))

    let idle () =
        runtime.Run(fun () ->
            runtime.Stepping.IsEmpty
            && store.Sessions()
               |> List.forall (fun session -> (runtime.Publication session.id).IsNone)
            && runtime.Suspensions() |> Array.forall parked)

    TestWait.Until(idle, timeout)

let settle (f: Fixture) =
    task {
        let! idle = f.host.WhenIdle within
        Expect.isTrue idle "host became idle"
    }

/// The derived display state from one committed observation, or None when the Session does not exist.
let sessionState (f: Fixture) id =
    f.host.ObserveSession id
    |> Option.map (fun observed ->
        SessionState.derive observed.summary.session observed.summary.unfinishedTasks observed.stepping)

let isAttached (store: Store) session message =
    store.Log session
    |> List.exists (fun row -> row.message.id = message && not row.queued)

let expectObservation (f: Fixture) id stage =
    let summary = listedSession f.store id
    let cached = f.host.ObserveSession(id).Value
    let live = f.host.ObserveSession(id, liveInstructions = true).Value

    // A rebuild from SQLite is the oracle for the incrementally cached token costs.
    let rebuild liveInstructions =
        f.host.Runtime.InvalidateObservation id
        f.host.ObserveSession(id, liveInstructions = liveInstructions).Value

    let rebuiltLive = rebuild true
    let rebuilt = rebuild false

    Expect.equal cached.summary summary stage
    Expect.equal cached.stepping (f.host.IsStepping id) stage
    Expect.equal cached.estimatedTokens rebuilt.estimatedTokens stage
    Expect.equal live.estimatedTokens rebuiltLive.estimatedTokens stage
    cached.estimatedTokens

let eventually (check: unit -> bool) message =
    waitUntil within (fun _ -> Task.FromResult(check ())) message

let send (f: Fixture) session text =
    match f.host.Send(session, [ Part.Text text ]) with
    | Ok _ -> ()
    | Error message -> failtest message

let lastText (bodies: MessageBody list) =
    bodies
    |> List.tryPick (function
        | MessageBody.Assistant turn ->
            turn.parts
            |> List.tryPick (function
                | Part.Text text -> Some text
                | _ -> None)
        | _ -> None)

let hasResult callId predicate (bodies: MessageBody list) =
    bodies
    |> List.exists (function
        | MessageBody.Result(id, reply) when id = callId -> predicate reply
        | _ -> false)

let notifications (bodies: MessageBody list) =
    bodies
    |> List.choose (function
        | MessageBody.Input(Source.Task id, parts) -> Some(id, parts)
        | _ -> None)

let private oldToolOutput = "let path = \"C:\\work\\例.fs\"\n" + String('a', 6_000)

let seedCompaction (f: Fixture) id recentSize =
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

let summaryWithHistory text =
    MessageBody.Summary(
        text
        + "\n\nQuery earlier messages with session_query SQL, including rows before this summary."
    )

let expectNoArchive (f: Fixture) id =
    Expect.isFalse
        (Directory.Exists(Path.Combine(f.store.SessionDirectory id, "archive")))
        "compaction creates no archive directory"

let sessionText (SessionId id) = id

let historyCalls (f: Fixture) caller arguments =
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

let sqlCall (sql: string) = J.objectText [ "sql", J.text sql ]

let historyRows (text: string) =
    (System.Text.Json.JsonElement.Parse text).GetProperty("rows")

let historyText =
    function
    | Outcome.Returned [ Part.Text text ] -> text
    | outcome -> failtestf "Expected an inline history result, got %O." outcome

let sendWhenIdle (f: Fixture) id text =
    f.host.SendWhenIdle(
        id,
        Source.User,
        [ Part.Text text ],
        { id = text; digest = "digest:" + text },
        None,
        (None: int64 option)
    )
    |> Result.defaultWith failtest

/// Encodes scripted calls as user text for `commandModel` through the stored assistant body codec.
let encodeCalls calls =
    StoreJson.encodeBody (MessageBody.Assistant(turn "" calls))

let commandModel onRequest =
    {
        stream =
            fun request _ _ ->
                onRequest request

                let calls =
                    match (List.last request.messages).body with
                    | MessageBody.Input(Source.User, [ Part.Text command ]) ->
                        match StoreJson.decodeBody command with
                        | MessageBody.Assistant scripted -> scripted.calls
                        | _ -> []
                    | _ -> []

                Task.FromResult(Ok(turn "handled" calls))
    }

let invoke (f: Fixture) (parent: Session) calls = send f parent.id (encodeCalls calls)

let outcomeOf (f: Fixture) (parent: Session) id =
    f.Bodies parent.id
    |> List.pick (function
        | MessageBody.Result(callId, TaskReply.Finished outcome) when id = callId -> Some outcome
        | _ -> None)

let signal () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)


let recoverHost (store: Store, config: HostConfig) =
    StartupRecovery.run store (config.clock ()) ignore
    Host.Start(store, config)


let dedicated action =
    Task.Factory.StartNew(
        Func<_>(action),
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default
    )
