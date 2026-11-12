module Galatea.Runtime.SchedulingTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private contentLimits =
    { maxParts = 32
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private body value = Content.text contentLimits value |> ok
let private exact value = ExactText.tryCreate 4096L value |> ok

let private source = InputSource.User

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private declaration =
    { name = "work"
      description = "Controlled test work"
      inputSchema = exact "{}"
      contractKey = "work-v1" }

let private binding directory =
    { model = "test"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = directory
      tools = set [ "work" ] }

let private message directory id text =
    { requestId = id
      selector = "main"
      requestedWorkdir = None
      binding = binding directory
      content = body text }

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 10L
            outputTokens = Some 5L } }

let private request (store: Store) directory (receipt: EntryReceipt) =
    let history, envelopes = store.Conversation(receipt.session, contentLimits) |> ok

    { facts =
        { session = receipt.session
          binding = binding directory
          prefix = body "instructions"
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          prefixDigest = "prefix"
          tools = [ declaration ]
          inputs = [ receipt.entry ] }
      conversation =
        store.PendingInputs receipt.session
        |> ok
        |> List.filter (fun input -> input.id = receipt.entry)
        |> Transcript.appendInputs history
      envelopes = envelopes }

let private temporary action =
    task {
        let directory =
            Path.Combine(Path.GetTempPath(), "galatea-scheduling-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory directory |> ignore

        try
            return! action directory
        finally
            Directory.Delete(directory, true)
    }

let private toolCall id =
    ModelItem.ToolCall
        { providerCallId = id
          name = "work"
          arguments = exact "{}" }

let private gates () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let private pump (execution: Execution) session predicate =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 3.0)

        while not (predicate ()) do
            let! _ = execution.Step(session, deadline.Token)
            do! Task.Delay(5, deadline.Token)
    }

let private settings tools model =
    { context = ContextPolicy.defaults
      contentLimits = contentLimits
      model = fun _ -> model

      tools = tools
      prefix = fun _ -> body "instructions"

      notify = ignore
      clock = now
      operationTimeout = TimeSpan.FromSeconds 5.0
      inlineResultBytes = 2048L

      limits = ExecutionLimits.defaults }

let private emptyModel =
    { imageDetailPolicy = ImageDetailPolicy.PerImage
      turn = fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response [])) }

let private tool key execute =
    { declaration = declaration
      summarize = CallSummary.generic
      prepare =
        fun id request ->
            key id request
            |> Result.map (fun resources ->
                { resources = resources
                  run = fun context cancellation -> execute context request cancellation }) }

let private prepareSessionWithResources (store: Store) directory selector items resources =
    let receipt =
        store.AdmitMessage(
            contentLimits,
            { message directory selector "work" with
                selector = selector }
        )
        |> ok

    let _, observation =
        store.BeginModelStep(request store directory receipt, now ()) |> ok

    let _, calls, _ =
        store.CommitTurn(contentLimits, observation.id, response items, (fun _ _ -> Ok resources), now ())
        |> ok

    receipt.session, calls

let private prepareSession store directory selector items key =
    prepareSessionWithResources store directory selector items (CallResources.execution key)

let private prepare store directory items key =
    prepareSession store directory "main" items key

let private prepareGoalCall (store: Store) directory =
    let receipt =
        store.AdmitMessage(contentLimits, message directory "goal-call" "work") |> ok

    store.ApplyControl(
        contentLimits,
        receipt.session,
        "goal",
        source,
        SessionControl.Goal(0L, Some(exact "Finish work")),
        Instant 1L
    )
    |> ok
    |> ignore

    let inputs = store.PendingInputs receipt.session |> ok

    let _, observation =
        store.BeginModelStep(
            (let requestFactsSource = request store directory receipt

             { requestFactsSource with
                 facts =
                     { requestFactsSource.facts with
                         inputs = inputs |> List.map _.id }
                 conversation = Transcript.appendInputs [] inputs }),
            Instant 1L
        )
        |> ok

    let _, calls, _ =
        store.CommitTurn(
            contentLimits,
            observation.id,
            response [ toolCall "work" ],
            (fun _ _ -> Ok(CallResources.execution None)),
            Instant 2L
        )
        |> ok

    receipt.session, calls.Head

let tests =
    testList
        "scheduling"
        [ testList
              "e2e"
              [ testCaseTask "model and tool steps keep distinct invocation identities"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let seen = ResizeArray<OperationContext>()
                                    let mutable models = 0

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                                          turn =
                                            fun context _ _ ->
                                                seen.Add context
                                                models <- models + 1

                                                if models = 3 then
                                                    store.AdmitMessage(
                                                        contentLimits,
                                                        message directory "second" "new task"
                                                    )
                                                    |> ok
                                                    |> ignore

                                                let items =
                                                    if models <= 2 then
                                                        [ toolCall (string models) ]
                                                    else
                                                        [ ModelItem.Text(body "done") ]

                                                Task.FromResult(CallOutcome.Returned(response items)) }

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun context _ _ ->
                                            seen.Add context

                                            if models = 1 then
                                                store.AdmitMessage(
                                                    contentLimits,
                                                    message directory "steering" "also check this"
                                                )
                                                |> ok
                                                |> ignore

                                            Task.FromResult(CallOutcome.Returned(Some(body "result"))))

                                    let execution = Execution(store, settings [ adapter ] model)
                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    Expect.equal seen.Count 6 "tool cycle and a queued new response"

                                    return
                                        Expect.equal
                                            (seen |> Seq.map _.callId |> Seq.distinct |> Seq.length)
                                            6
                                            "invocations keep distinct identities"
                                })

                    }
                testCaseTask "cancellation and pause allow explicit resume after tools finish"
                <| fun () ->
                    task {
                        for control in [ SessionControl.Cancel; SessionControl.Pause ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok
                                        let seen = ResizeArray<OperationContext>()
                                        let started, release = gates (), gates ()
                                        let mutable models = 0

                                        let model =
                                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                                              turn =
                                                fun context _ _ ->
                                                    seen.Add context
                                                    models <- models + 1

                                                    Task.FromResult(
                                                        CallOutcome.Returned(
                                                            response (if models = 1 then [ toolCall "work" ] else [])
                                                        )
                                                    ) }

                                        let adapter =
                                            tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                                task {
                                                    started.SetResult()
                                                    do! release.Task
                                                    return CallOutcome.Returned(Some(body "result"))
                                                })

                                        let receipt =
                                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                        let execution = Execution(store, settings [ adapter ] model)

                                        do! (pump execution receipt.session (fun () -> started.Task.IsCompleted))


                                        store.ApplyControl(
                                            contentLimits,
                                            receipt.session,
                                            "stop",
                                            source,
                                            control,
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        if control = SessionControl.Pause then
                                            let! awaited3 = execution.Step(receipt.session, CancellationToken.None)
                                            awaited3 |> ignore

                                        store.ApplyControl(
                                            contentLimits,
                                            receipt.session,
                                            "resume",
                                            source,
                                            SessionControl.Resume,
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        store.AdmitMessage(contentLimits, message directory "continue" "continue")
                                        |> ok
                                        |> ignore

                                        release.SetResult()
                                        do! (pump execution receipt.session (fun () -> seen.Count = 2))
                                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                        Expect.equal seen.Count 2 "one model step before and after resume"

                                        return
                                            Expect.notEqual
                                                seen[0].callId
                                                seen[1].callId
                                                "resume starts a distinct invocation"
                                    })

                    }
                testCaseTask "output repair suspends on model failure until explicit resume"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let seen = ResizeArray<OperationContext>()

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                                          turn =
                                            fun context _ _ ->
                                                seen.Add context

                                                let outcome =
                                                    match seen.Count with
                                                    | 1 ->
                                                        CallOutcome.Returned
                                                            { response [] with
                                                                stopReason = StopReason.OutputLimit }
                                                    | 2 -> CallOutcome.Failed(Problem.create (body "provider failure"))
                                                    | _ -> CallOutcome.Returned(response [])

                                                Task.FromResult outcome }

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let execution = Execution(store, settings [] model)
                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    Expect.equal seen.Count 2 "failure suspends the repair loop"
                                    Expect.notEqual seen[0].callId seen[1].callId "repair starts a distinct invocation"

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    Expect.equal seen.Count 3 "explicit resume starts a new request"

                                    return
                                        Expect.notEqual
                                            seen[2].callId
                                            seen[1].callId
                                            "resume starts a distinct invocation"
                                })

                    }
                testCaseTask "storage failure inside a tool stops dispatch without recording a refusal"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let _, calls = prepare store directory [ toolCall "failure" ] None

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                            task {
                                                store.Transact(fun transaction ->
                                                    StoreRecords.scalar transaction "SELECT * FROM missing_table;" []
                                                    |> ignore)
                                                |> ok

                                                return CallOutcome.Returned None
                                            })

                                    let execution = Execution(store, settings [ adapter ] emptyModel)
                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 3.)
                                    let mutable failure = false

                                    try
                                        do! execution.Run(stop.Token)
                                    with
                                    | :? StoreFailure -> failure <- true
                                    | :? AggregateException as errors ->
                                        failure <-
                                            errors.Flatten().InnerExceptions
                                            |> Seq.exists (fun error -> error :? StoreFailure)

                                    Expect.isTrue failure "the host observes the infrastructure failure"

                                    let observations =
                                        store.Observations()
                                        |> ok
                                        |> List.filter (fun observation -> observation.id = calls.Head.id)

                                    return
                                        Expect.all
                                            observations
                                            (fun observation -> observation.outcome.IsNone)
                                            "no false tool outcome commits"
                                })

                    }
                testCaseTask "Session status remains coherent while model work commits"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let first =
                                        store.AdmitMessage(contentLimits, message directory "initial" "work") |> ok

                                    use start = new ManualResetEventSlim(false)

                                    let writer =
                                        Task.Run(fun () ->
                                            start.Wait()

                                            for index in 1..300 do
                                                let receipt =
                                                    if index = 1 then
                                                        first
                                                    else
                                                        store.AdmitMessage(
                                                            contentLimits,
                                                            message directory (string index) "work"
                                                        )
                                                        |> ok

                                                let _, observation =
                                                    store.BeginModelStep(request store directory receipt, now ())
                                                    |> ok

                                                Thread.Yield() |> ignore

                                                store.CommitTurn(
                                                    contentLimits,
                                                    observation.id,
                                                    response [],
                                                    (fun _ _ -> Error "No tools"),
                                                    now ()
                                                )
                                                |> ok
                                                |> ignore)

                                    let mutable mixed = false
                                    let mutable samples = 0
                                    start.Set()

                                    while not writer.IsCompleted do
                                        let status = store.SessionStatus first.session |> ok |> Option.get

                                        mixed <-
                                            mixed
                                            || ((status.state = SessionState.Running) <> (status.runningCalls = 1))

                                        samples <- samples + 1
                                        do! System.Threading.Tasks.Task.Delay(1)

                                    do! writer
                                    Expect.isGreaterThan samples 0 "reader overlaps the writer"
                                    return Expect.isFalse mixed "a status contains facts from one committed state"
                                })

                    }
                testCaseTask "storage failure during claim stops provider IO and shutdown suspends the Session"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "work" "work") |> ok

                                    store.Transact(fun transaction ->
                                        StoreRecords.execute
                                            transaction
                                            "CREATE TEMP TRIGGER refuse_claim BEFORE INSERT ON observations BEGIN SELECT RAISE(ABORT, 'injected claim failure'); END;"
                                            []
                                        |> ignore)
                                    |> ok

                                    let mutable calls = 0

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ _ _ ->
                                                    calls <- calls + 1
                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                    let execution = Execution(store, settings [] model)
                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                    do!
                                        (Galatea.TestSupport.throwsTask<StoreFailure>
                                            (fun () -> task { return! execution.Run(stop.Token) })
                                            "claim storage failure exits the scheduler")

                                    Expect.equal calls 0 "no adapter ran"

                                    Expect.isTrue
                                        (store.Controls receipt.session |> ok).paused
                                        "host shutdown suspends pending work without relabelling the storage failure"

                                    return Expect.isEmpty (store.ActiveCalls() |> ok) "failed claim rolled back"
                                })

                    }
                testCaseTask "cancellation stops a running tool without proving physical termination"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let session, call = prepareGoalCall store directory
                                    let started, cancelled = gates (), gates ()

                                    let physical =
                                        TaskCompletionSource<CallOutcome<AgentContent option>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let mutable current = 10L

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ token ->
                                            token.Register(fun () -> cancelled.TrySetResult() |> ignore) |> ignore
                                            started.TrySetResult() |> ignore
                                            physical.Task)

                                    let execution =
                                        Execution(
                                            store,
                                            { settings [ adapter ] emptyModel with
                                                clock = fun () -> Instant(Interlocked.Read(&current)) }
                                        )

                                    try
                                        let! awaited11 = execution.Step(session, CancellationToken.None)
                                        awaited11 |> ignore
                                        do! started.Task.WaitAsync(TimeSpan.FromSeconds 3.0)

                                        store.ApplyControl(
                                            contentLimits,
                                            session,
                                            "cancel",
                                            source,
                                            SessionControl.Cancel,
                                            Instant 20L
                                        )
                                        |> ok
                                        |> ignore

                                        Interlocked.Exchange(&current, 20L) |> ignore
                                        let! awaited13 = execution.Step(session, CancellationToken.None)
                                        awaited13 |> ignore
                                        do! cancelled.Task.WaitAsync(TimeSpan.FromSeconds 3.0)
                                        do! execution.Drain()

                                        Expect.isFalse
                                            physical.Task.IsCompleted
                                            "the cancellation signal does not establish physical termination"

                                        let observation =
                                            store.Observations()
                                            |> ok
                                            |> List.find (fun observation -> observation.id = call.id)

                                        match observation.outcome with
                                        | Some(CallOutcome.Indeterminate _) -> return ()
                                        | outcome ->
                                            return failtestf "Expected an unknown external outcome, got %A" outcome
                                    finally
                                        physical.TrySetResult(CallOutcome.Returned None) |> ignore
                                })

                    }
                testCaseTask "unchanged running work does not rebuild Session snapshots"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let session, _ = prepare store directory [ toolCall "pending" ] None
                                    let entered, release = gates (), gates ()

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                            task {
                                                entered.TrySetResult() |> ignore
                                                do! release.Task
                                                return CallOutcome.Returned None
                                            })

                                    let updates = ResizeArray<SessionId>()

                                    let configuration =
                                        { settings [ adapter ] emptyModel with
                                            notify =
                                                function
                                                | RuntimeEvent.SessionChanged id -> updates.Add id
                                                | _ -> () }

                                    let execution = Execution(store, configuration)

                                    let step () =
                                        task {
                                            let! _ = execution.Step(session, CancellationToken.None)
                                            return ()
                                        }

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! step ()
                                                    do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                                                    Expect.sequenceEqual
                                                        updates
                                                        [ session ]
                                                        "start and visit publish one committed snapshot"

                                                    updates.Clear()

                                                    for _ in 1..4 do
                                                        do! step ()

                                                    Expect.isEmpty
                                                        updates
                                                        "visiting unchanged work requires no snapshot"

                                                    store.ApplyControl(
                                                        contentLimits,
                                                        session,
                                                        "pause",
                                                        source,
                                                        SessionControl.Pause,
                                                        now ()
                                                    )
                                                    |> ok
                                                    |> ignore

                                                    do! step ()

                                                    Expect.sequenceEqual
                                                        updates
                                                        [ session ]
                                                        "changed controls still publish during a running call"

                                                    updates.Clear()
                                                    do! step ()

                                                    return
                                                        Expect.isEmpty updates "a stable pause is not published again"
                                                })
                                            (fun () ->
                                                task {
                                                    release.TrySetResult() |> ignore
                                                    return! execution.Drain()
                                                }))
                                })

                    }
                testCaseTask "scheduler candidates omit idle history and retain new and cancelled running work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    for index in 1..8 do
                                        prepareSession store directory (string index) [] None |> ignore

                                    Expect.isEmpty
                                        (store.SchedulingSessions() |> ok)
                                        "idle open Sessions need no dispatch scan"

                                    let receipt =
                                        store.AdmitMessage(
                                            contentLimits,
                                            { message directory "new" "new work" with
                                                selector = "1" }
                                        )
                                        |> ok

                                    Expect.equal
                                        (store.SchedulingSessions() |> ok)
                                        [ receipt.session ]
                                        "new input is visible immediately"

                                    let _, observation =
                                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "close",
                                        source,
                                        SessionControl.Close,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.SchedulingSessions() |> ok)
                                        [ receipt.session ]
                                        "an ended Session remains eligible for cancellation of its running model"

                                    store.CleanHistory(0L, 1024) |> ok |> ignore

                                    Expect.equal
                                        (store.Conversation(receipt.session, contentLimits) |> ok)
                                        ([], [])
                                        "closed context is released before the late response"

                                    store.CommitTurn(
                                        contentLimits,
                                        observation.id,
                                        response [],
                                        (fun _ _ -> Error "No tools"),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    return
                                        Expect.isEmpty
                                            (store.SchedulingSessions() |> ok)
                                            "settled cancelled work needs no further scan"
                                })

                    }
                testCaseTask "idle host waits for a committed message without periodic Session notifications"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    store.AdmitMessage(contentLimits, message directory "first" "hello")
                                    |> ok
                                    |> ignore

                                    let idle, second = gates (), gates ()
                                    let mutable notifications = 0
                                    let mutable turns = 0

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                                          turn =
                                            fun _ _ _ ->
                                                if Interlocked.Increment(&turns) = 2 then
                                                    second.TrySetResult() |> ignore

                                                Task.FromResult(CallOutcome.Returned(response [])) }

                                    let configuration =
                                        { settings [] model with
                                            notify =
                                                function
                                                | RuntimeEvent.SessionChanged session ->
                                                    Interlocked.Increment(&notifications) |> ignore

                                                    if store.SessionState session |> ok = SessionState.Idle then
                                                        idle.TrySetResult() |> ignore
                                                | _ -> () }

                                    let execution = Execution(store, configuration)
                                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                    let running = execution.Run cancellation.Token

                                    let await (work: Task) =
                                        task { return! work.WaitAsync(TimeSpan.FromSeconds 3.) }

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! await idle.Task
                                                    do! System.Threading.Tasks.Task.Delay(100)
                                                    let before = Volatile.Read(&notifications)
                                                    do! System.Threading.Tasks.Task.Delay(100)

                                                    Expect.equal
                                                        (Volatile.Read(&notifications))
                                                        before
                                                        "idle waiting emits no polling updates"

                                                    store.AdmitMessage(
                                                        contentLimits,
                                                        message directory "second" "new guidance"
                                                    )
                                                    |> ok
                                                    |> ignore

                                                    do! await second.Task

                                                    return
                                                        Expect.equal turns 2 "a committed message wakes the same host"
                                                })
                                            (fun () ->
                                                task {
                                                    cancellation.Cancel()
                                                    return! await running
                                                }))
                                })

                    }
                testCaseTask "scheduler candidates retain natural goal stops without pending input"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "goal" "work") |> ok

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "set-goal",
                                        source,
                                        SessionControl.Goal(0L, Some(exact "Finish work")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let inputs = store.PendingInputs receipt.session |> ok

                                    let _, observation =
                                        store.BeginModelStep(
                                            (let requestFactsSource = request store directory receipt

                                             { requestFactsSource with
                                                 facts =
                                                     { requestFactsSource.facts with
                                                         inputs = inputs |> List.map _.id }
                                                 conversation = Transcript.appendInputs [] inputs }),
                                            now ()
                                        )
                                        |> ok

                                    store.CommitTurn(
                                        contentLimits,
                                        observation.id,
                                        response [],
                                        (fun _ _ -> Error "No tools"),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isFalse
                                        (store.HasUsefulInput receipt.session |> ok)
                                        "the model consumed all guidance"

                                    Expect.isEmpty (store.ActiveCalls() |> ok) "the model stopped"

                                    Expect.equal
                                        (store.SchedulingSessions() |> ok)
                                        [ receipt.session ]
                                        "the goal still needs continuation"

                                    return
                                        Expect.isSome
                                            (store.PrepareContinuation(receipt.session, contentLimits) |> ok)
                                            "the candidate produces its bounded continuation"
                                })

                    }
                testCaseTask "host liveness includes saved tool outcomes but excludes paused work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let session, calls = prepare store directory [ toolCall "queued" ] None

                                    let execution =
                                        Execution(
                                            store,
                                            settings
                                                [ tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                                      Task.FromResult(CallOutcome.Returned None)) ]
                                                emptyModel
                                        )

                                    Expect.isTrue
                                        execution.HasPendingWork
                                        "admitted tool can run without another client"

                                    Expect.equal
                                        (store.ToolReadiness(calls.Head) |> ok)
                                        ToolReadiness.Ready
                                        "queued work is ready"

                                    Expect.isTrue execution.IsBusy "ready work keeps EOF waiting"
                                    let _, observation = store.StartTool(calls.Head.id, now ()) |> ok

                                    Expect.equal
                                        (store.ToolReadiness(calls.Head) |> ok)
                                        ToolReadiness.Running
                                        "claim changes readiness atomically"

                                    store.CompleteTool(
                                        contentLimits,
                                        observation.id,
                                        CallOutcome.Refused(Problem.create (body "Retry later.")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isTrue execution.HasPendingWork "the saved result needs a model response"
                                    Expect.isTrue execution.IsBusy "the result is available immediately"

                                    Expect.equal
                                        (store.ToolReadiness(calls.Head) |> ok)
                                        ToolReadiness.Settled
                                        "the refusal is a saved tool outcome"

                                    Expect.isEmpty (store.ReadyTools(session) |> ok) "dispatch uses the same readiness"

                                    Expect.isError
                                        (store.StartTool(calls.Head.id, now ()))
                                        "the original tool cannot be replayed"

                                    Expect.equal
                                        (store.SchedulingSessions() |> ok)
                                        [ session ]
                                        "the result keeps its Session in the candidate set"

                                    store.ApplyControl(
                                        contentLimits,
                                        session,
                                        "pause",
                                        source,
                                        SessionControl.Pause,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isFalse execution.HasPendingWork "paused result processing cannot advance"

                                    Expect.equal
                                        (store.ToolReadiness(calls.Head) |> ok)
                                        ToolReadiness.Settled
                                        "pause does not change the saved outcome"

                                    return
                                        Expect.equal
                                            (store.SchedulingSessions() |> ok)
                                            [ session ]
                                            "dispatch retains authority over paused candidates"
                                })

                    }
                testCaseTask "a model step starts directly and cannot enter the tool queue"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "direct" "work") |> ok

                                    let prepared = request store directory receipt
                                    let call, observation = store.BeginModelStep(prepared, now ()) |> ok

                                    Expect.equal
                                        (store.CallState call.id |> ok)
                                        CallState.Running
                                        "the committed model step is already running"

                                    Expect.isTrue
                                        (store.ModelInFlight receipt.session |> ok)
                                        "one model slot belongs to this Session"

                                    Expect.isEmpty
                                        (store.ReadyTools receipt.session |> ok)
                                        "model requests are never queued as tools"

                                    Expect.isError
                                        (store.StartTool(call.id, now ()))
                                        "tool dispatch refuses a model request"

                                    Expect.isError
                                        (store.BeginModelStep(prepared, now ()))
                                        "the Session cannot start a second request"

                                    return
                                        Expect.equal
                                            (store.Observations() |> ok)
                                            [ observation ]
                                            "rejected starts create no observation records"
                                })

                    }
                testCaseTask "claimed tools stay busy before worker registration"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let session, calls = prepare store directory [ toolCall "queued" ] None
                                    let mutable current: Execution option = None
                                    let observed = ResizeArray<CallState * bool * bool>()

                                    let configuration =
                                        { settings
                                              [ tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                                    Task.FromResult(CallOutcome.Returned None)) ]
                                              emptyModel with
                                            notify =
                                                function
                                                | RuntimeEvent.CallChanged(call, _, CallState.Running) when
                                                    call.id = calls.Head.id
                                                    ->
                                                    observed.Add(
                                                        store.CallState call.id |> ok,
                                                        current.Value.IsBusy,
                                                        current.Value.HasPendingWork
                                                    )
                                                | _ -> () }

                                    let execution = Execution(store, configuration)
                                    current <- Some execution
                                    do! execution.RunUntilIdle(session, CancellationToken.None)

                                    Expect.equal
                                        (Seq.toList observed)
                                        [ CallState.Running, true, true ]
                                        "a committed claim keeps both host work queries active"

                                    Expect.isFalse execution.IsBusy "completed work releases the host"
                                    return Expect.isFalse execution.HasPendingWork "no future work remains"
                                })

                    }
                testCaseTask "a running scheduler rejects another driver and permits live state queries"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                                    let execution = Execution(store, settings [] emptyModel)
                                    let host = execution.Run(stop.Token)

                                    let rejected drive =
                                        task {
                                            let mutable error = ""

                                            try
                                                do! drive ()
                                            with :? InvalidOperationException as failure ->
                                                error <- failure.Message

                                            Expect.stringContains
                                                error
                                                "active scheduler owner"
                                                "concurrent driving fails immediately"
                                        }

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        rejected (fun () ->
                                                            task {
                                                                let! _ =
                                                                    execution.Step(
                                                                        receipt.session,
                                                                        CancellationToken.None
                                                                    )

                                                                return ()
                                                            })

                                                    do!
                                                        rejected (fun () ->
                                                            task {
                                                                return!
                                                                    execution.RunUntilIdle(
                                                                        receipt.session,
                                                                        CancellationToken.None
                                                                    )

                                                            })

                                                    do! rejected (fun () -> task { return! execution.Drain() })

                                                    do! rejected (fun () -> task { execution.Recover() })
                                                    execution.IsBusy |> ignore
                                                    execution.HasPendingWork |> ignore
                                                    return execution.EstimateContext receipt.session |> ignore
                                                })
                                            (fun () ->
                                                task {
                                                    stop.Cancel()

                                                    try
                                                        return! host
                                                    with :? OperationCanceledException ->
                                                        return ()
                                                }))

                                    do!
                                        (Galatea.TestSupport.throwsTask<exn>
                                            (fun () ->
                                                task {
                                                    return!
                                                        execution.RunUntilIdle(
                                                            receipt.session,
                                                            CancellationToken.None
                                                        )

                                                })
                                            "a stopped host cannot resume its own execution object")
                                })

                    }
                testCaseTask "run cancellation commits a returned model result before releasing ownership"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    store.AdmitMessage(contentLimits, message directory "first" "work")
                                    |> ok
                                    |> ignore

                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                                    let mutable calls = 0

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ _ _ ->
                                                    Interlocked.Increment(&calls) |> ignore
                                                    let returned = Task.FromResult(CallOutcome.Returned(response []))
                                                    stop.Cancel()
                                                    returned }

                                    let execution = Execution(store, settings [] model)
                                    do! execution.Run(stop.Token).WaitAsync(TimeSpan.FromSeconds 5.0)
                                    let observations = store.Observations() |> ok
                                    Expect.equal observations.Length 1 "only one provider observation was started"

                                    Expect.isSome
                                        observations.Head.completedAt
                                        "Run committed the returned result during cleanup"

                                    Expect.equal
                                        observations.Head.usage
                                        (response []).usage
                                        "known usage survives cancellation"

                                    return Expect.equal calls 1 "cleanup does not repeat provider IO"
                                })

                    }
                testCaseTask "run retains a scheduler failure while committing already returned work"
                <| fun () ->
                    task {
                        for failure in
                            [ InvalidOperationException("scheduler failed") :> exn
                              OperationCanceledException("foreign cancellation", CancellationToken(true)) :> exn ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        store.AdmitMessage(contentLimits, message directory "first" "work")
                                        |> ok
                                        |> ignore

                                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                                        let mutable failClock = 0
                                        let mutable calls = 0

                                        let model =
                                            { emptyModel with
                                                turn =
                                                    fun _ _ _ ->
                                                        Interlocked.Increment(&calls) |> ignore
                                                        Volatile.Write(&failClock, 1)
                                                        Task.FromResult(CallOutcome.Returned(response [])) }

                                        let configuration =
                                            { settings [] model with
                                                clock =
                                                    fun () ->
                                                        if Interlocked.Exchange(&failClock, 0) = 1 then
                                                            raise failure

                                                        now () }

                                        let execution = Execution(store, configuration)
                                        let mutable observed: exn option = None

                                        try
                                            do! execution.Run(stop.Token).WaitAsync(TimeSpan.FromSeconds 5.0)

                                        with error ->
                                            observed <- Some error

                                        Expect.isTrue
                                            (obj.ReferenceEquals(observed.Value, failure))
                                            "the primary failure is preserved"

                                        let observations = store.Observations() |> ok
                                        Expect.equal observations.Length 1 "cleanup keeps the original CallObservation"

                                        Expect.isSome
                                            observations.Head.completedAt
                                            "scheduler failure still commits returned work"

                                        return Expect.equal calls 1 "cleanup does not repeat provider IO"
                                    })

                    }
                testCaseTask "run joins work and preserves scheduler and cancellation callback failures"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    store.AdmitMessage(contentLimits, message directory "first" "work")
                                    |> ok
                                    |> ignore

                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                                    let pending =
                                        TaskCompletionSource<CallOutcome<TurnResponse>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let entered = gates ()
                                    let mutable failClock = 0
                                    let primary = InvalidOperationException("scheduler failed")

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ _ cancellation ->
                                                    cancellation.Register(fun () ->
                                                        invalidOp "cancellation callback failed")
                                                    |> ignore

                                                    Volatile.Write(&failClock, 1)
                                                    entered.TrySetResult() |> ignore
                                                    pending.Task }

                                    let configuration =
                                        { settings [] model with
                                            clock =
                                                fun () ->
                                                    if Interlocked.Exchange(&failClock, 0) = 1 then
                                                        raise primary

                                                    now () }

                                    let execution =
                                        Execution(
                                            store,
                                            configuration,
                                            shutdownTimeout = TimeSpan.FromMilliseconds 200.
                                        )

                                    let mutable observed: AggregateException option = None

                                    try
                                        let host = execution.Run(stop.Token)
                                        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                        execution.Wake()
                                        do! host.WaitAsync(TimeSpan.FromSeconds 5.0)
                                    with :? AggregateException as error ->
                                        observed <- Some error

                                    let errors = observed.Value.Flatten().InnerExceptions

                                    Expect.isTrue
                                        (obj.ReferenceEquals(errors[0], primary))
                                        "scheduler failure remains first"

                                    Expect.isTrue
                                        (errors
                                         |> Seq.exists (fun error -> error.Message = "cancellation callback failed"))
                                        "cleanup preserves the callback failure"

                                    let observations = store.Observations() |> ok

                                    Expect.isSome
                                        observations.Head.completedAt
                                        "callback failure does not skip result collection"

                                    return pending.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                                })

                    }
                testCaseTask "run recovery rejection leaves prior active work untouched"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let entered = gates ()

                                    let pending =
                                        TaskCompletionSource<CallOutcome<TurnResponse>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let mutable cancelled = 0

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ _ cancellation ->
                                                    cancellation.Register(fun () ->
                                                        Interlocked.Increment(&cancelled) |> ignore)
                                                    |> ignore

                                                    entered.TrySetResult() |> ignore
                                                    pending.Task }

                                    let execution = Execution(store, settings [] model)

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        (pump execution receipt.session (fun () ->
                                                            entered.Task.IsCompleted))

                                                    let original = store.Observations() |> ok
                                                    let mutable rejected = false

                                                    try
                                                        do! execution.Run(CancellationToken.None)
                                                    with :? InvalidOperationException as error ->
                                                        rejected <- error.Message.Contains "Recovery requires"

                                                    Expect.isTrue
                                                        rejected
                                                        "Run rejects recovery over existing in-memory work"

                                                    Expect.equal
                                                        (store.Observations() |> ok)
                                                        original
                                                        "rejected recovery does not alter the CallObservation"

                                                    return
                                                        Expect.equal
                                                            (Volatile.Read(&cancelled))
                                                            0
                                                            "rejected startup does not invoke cleanup"
                                                })
                                            (fun () ->
                                                task {
                                                    pending.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                                                    return! execution.Drain()
                                                }))
                                })

                    }
                testCaseTask "run cancellation waits for source preparation without a separate drain"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    store.AdmitMessage(contentLimits, message directory "first" "work")
                                    |> ok
                                    |> ignore

                                    use entered = new ManualResetEventSlim(false)
                                    use release = new ManualResetEventSlim(false)
                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                                    let mutable finished = 0

                                    let configuration =
                                        { settings [] emptyModel with
                                            prefix =
                                                fun _ ->
                                                    entered.Set()
                                                    release.Wait()
                                                    Volatile.Write(&finished, 1)
                                                    body "instructions" }

                                    let execution = Execution(store, configuration)
                                    let host = execution.Run(stop.Token)

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! awaited4 =
                                                        Galatea.TestSupport.TestWait.ForSignal(
                                                            entered.WaitHandle,
                                                            TimeSpan.FromSeconds 3.0
                                                        )

                                                    Expect.isTrue (awaited4) "source callback entered"
                                                    stop.Cancel()

                                                    return
                                                        Expect.isFalse
                                                            host.IsCompleted
                                                            "Run owns cleanup until source IO stops"
                                                })
                                            (fun () ->
                                                task {
                                                    release.Set()
                                                    stop.Cancel()
                                                    return! host.WaitAsync(TimeSpan.FromSeconds 5.0)
                                                }))

                                    return
                                        Expect.equal
                                            (Volatile.Read(&finished))
                                            1
                                            "source IO finished before Run returned"
                                })

                    }
                testCaseTask "run recovers abandoned observations even when scheduling is already cancelled"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let _, observation =
                                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                                    let execution = Execution(store, settings [] emptyModel)
                                    do! execution.Run(CancellationToken(true))

                                    let recovered =
                                        store.Observations()
                                        |> ok
                                        |> List.find (fun current -> current.id = observation.id)

                                    Expect.isSome
                                        recovered.completedAt
                                        "Run recovered the abandoned CallObservation before stopping"

                                    return
                                        Expect.notEqual
                                            recovered.outcome
                                            None
                                            "recovery records the unknown external outcome"
                                })

                    }
                testCaseTask "commit notifications can read state but cannot reenter the scheduler"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let mutable current: Execution option = None
                                    let rejections = ResizeArray<Task<bool>>()
                                    let mutable sawCommitted = false

                                    let configuration =
                                        { settings [] emptyModel with
                                            notify =
                                                fun event ->
                                                    let execution = current.Value
                                                    execution.IsBusy |> ignore
                                                    execution.HasPendingWork |> ignore
                                                    execution.EstimateContext receipt.session |> ignore

                                                    match event with
                                                    | RuntimeEvent.CallChanged(_, Some observation, _) when
                                                        observation.completedAt.IsSome
                                                        ->
                                                        sawCommitted <-
                                                            (store.Observations()
                                                             |> ok
                                                             |> List.find (fun stored -> stored.id = observation.id))
                                                                .completedAt.IsSome

                                                        rejections.Add(
                                                            execution.Step(receipt.session, CancellationToken.None)
                                                        )
                                                    | _ -> () }

                                    let execution = Execution(store, configuration)
                                    current <- Some execution
                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)

                                    Expect.isTrue
                                        sawCommitted
                                        "the notification observes an already committed CallObservation"

                                    Expect.equal
                                        rejections.Count
                                        1
                                        "a notification cannot become another scheduling owner"

                                    for rejected in rejections do
                                        do!
                                            (Galatea.TestSupport.throwsTask<InvalidOperationException>
                                                (fun () ->
                                                    task {
                                                        let! _ = rejected
                                                        return ()
                                                    })
                                                "the guard rejects the driver invoked synchronously by the notification")

                                    return
                                        Expect.isFalse
                                            execution.IsBusy
                                            "the completion scan finishes before idle is reported"
                                })

                    }
                testCaseTask "slow request files do not block another Session in the host loop"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let slow = store.AdmitMessage(contentLimits, message directory "slow" "work") |> ok
                                    use entered = new ManualResetEventSlim(false)
                                    use release = new ManualResetEventSlim(false)
                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                                    let fastEntered = gates ()

                                    let wait (session: Session) =
                                        if session.id = slow.session then
                                            entered.Set()
                                            release.Wait()

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun context _ _ ->
                                                    if context.session <> slow.session then
                                                        fastEntered.TrySetResult() |> ignore

                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                    let configuration =
                                        { settings [] model with
                                            prefix =
                                                fun session ->
                                                    wait session
                                                    body "instructions"
                                            limits =
                                                { ExecutionLimits.defaults with
                                                    maxRunningCalls = 1
                                                    maxProviderTurns = 1 } }

                                    let execution = Execution(store, configuration)
                                    let host = Task.Run(fun () -> execution.Run(stop.Token) :> Task)

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! awaited5 =
                                                        Galatea.TestSupport.TestWait.ForSignal(
                                                            entered.WaitHandle,
                                                            TimeSpan.FromSeconds 5.0
                                                        )

                                                    Expect.isTrue (awaited5) "slow file preparation entered"

                                                    store.AdmitMessage(
                                                        contentLimits,
                                                        { message directory "fast" "work" with
                                                            selector = "fast" }
                                                    )
                                                    |> ok
                                                    |> ignore

                                                    execution.Wake()

                                                    let! awaited6 =
                                                        Galatea.TestSupport.TestWait.ForTask(
                                                            fastEntered.Task,
                                                            TimeSpan.FromSeconds 5.0
                                                        )

                                                    Expect.isTrue
                                                        (awaited6)
                                                        "the host dispatches another Session before the slow files finish"

                                                    Expect.isFalse
                                                        release.IsSet
                                                        "the slow preparation remains blocked"

                                                    Expect.isTrue
                                                        execution.HasPendingWork
                                                        "physical file preparation keeps the host alive"

                                                    return
                                                        Expect.isNone
                                                            (execution.EstimateContext slow.session)
                                                            "queries do not trigger file reads"
                                                })
                                            (fun () ->
                                                task {
                                                    release.Set()
                                                    stop.Cancel()

                                                    try
                                                        do! host
                                                    with :? OperationCanceledException ->
                                                        ()

                                                    return ()
                                                }))
                                })

                    }
                testCaseTask "a failed preparation from an old binding cannot pause its replacement"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    use entered = new ManualResetEventSlim(false)
                                    use release = new ManualResetEventSlim(false)
                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                                    let dispatched = Collections.Concurrent.ConcurrentQueue<string>()

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ request _ ->
                                                    dispatched.Enqueue request.binding.model
                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                    let configuration =
                                        { settings [] model with
                                            prefix =
                                                fun session ->
                                                    if session.binding.model = "test" then
                                                        entered.Set()
                                                        release.Wait()
                                                        invalidOp "The old instruction directory is unreadable."

                                                    body "new instructions" }

                                    let execution = Execution(store, configuration)
                                    let driving = execution.RunUntilIdle(receipt.session, stop.Token)

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! awaited7 =
                                                        Galatea.TestSupport.TestWait.ForSignal(
                                                            entered.WaitHandle,
                                                            TimeSpan.FromSeconds 5.0
                                                        )

                                                    Expect.isTrue (awaited7) "old preparation entered"

                                                    store.ApplyControl(
                                                        contentLimits,
                                                        receipt.session,
                                                        "bind",
                                                        source,
                                                        SessionControl.Bind
                                                            { BindingChange.empty with
                                                                model = Some "replacement" },
                                                        now ()
                                                    )
                                                    |> ok
                                                    |> ignore

                                                    release.Set()

                                                    let! awaited8 =
                                                        Galatea.TestSupport.TestWait.ForTask(
                                                            driving,
                                                            TimeSpan.FromSeconds 5.0
                                                        )

                                                    Expect.isTrue (awaited8) "the replacement runs to idle"
                                                    do! driving

                                                    Expect.equal
                                                        (List.ofSeq dispatched)
                                                        [ "replacement" ]
                                                        "only current sources reach a provider"

                                                    return
                                                        Expect.isFalse
                                                            (store.Controls receipt.session |> ok).paused
                                                            "old IO failure is discarded"
                                                })
                                            (fun () ->
                                                task {
                                                    release.Set()
                                                    stop.Cancel()

                                                    try
                                                        do! driving
                                                    with :? OperationCanceledException ->
                                                        ()

                                                    return! execution.Drain()
                                                }))
                                })

                    }
                testCaseTask "cancel pause and close discard completed preparations without keeping the host alive"
                <| fun () ->
                    task {
                        for control in [ SessionControl.Cancel; SessionControl.Pause; SessionControl.Close ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        let receipt =
                                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                        use entered = new ManualResetEventSlim(false)
                                        use release = new ManualResetEventSlim(false)
                                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                                        let configuration =
                                            { settings [] emptyModel with
                                                prefix =
                                                    fun _ ->
                                                        entered.Set()
                                                        release.Wait()
                                                        body "instructions" }

                                        let execution = Execution(store, configuration)

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! awaited48 =
                                                            execution.Step(receipt.session, CancellationToken.None)

                                                        awaited48 |> ignore

                                                        let! awaited9 =
                                                            Galatea.TestSupport.TestWait.ForSignal(
                                                                entered.WaitHandle,
                                                                TimeSpan.FromSeconds 5.0
                                                            )

                                                        Expect.isTrue (awaited9) "preparation entered"

                                                        store.ApplyControl(
                                                            contentLimits,
                                                            receipt.session,
                                                            "stop",
                                                            source,
                                                            control,
                                                            now ()
                                                        )
                                                        |> ok
                                                        |> ignore

                                                        release.Set()

                                                        do! execution.RunUntilIdle(receipt.session, stop.Token)


                                                        Expect.isEmpty
                                                            (store.Observations() |> ok)
                                                            "stopped preparation cannot claim provider IO"

                                                        return
                                                            Expect.isFalse
                                                                execution.HasPendingWork
                                                                "completed unused preparation is removed"
                                                    })
                                                (fun () ->
                                                    task {
                                                        release.Set()
                                                        return! execution.Drain()
                                                    }))
                                    })

                    }
                testCaseTask "context estimates reuse prepared values and immediately reject changed authority"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let mutable reads = 0

                                    let configuration =
                                        { settings [] emptyModel with
                                            prefix =
                                                fun _ ->
                                                    Interlocked.Increment(&reads) |> ignore
                                                    body "instructions" }

                                    let execution = Execution(store, configuration)

                                    Expect.isNone
                                        (execution.EstimateContext receipt.session)
                                        "queries do not prepare a first request"

                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    let estimate = execution.EstimateContext receipt.session

                                    Expect.isSome
                                        estimate
                                        "an idle Session retains its latest prepared request estimate"

                                    Expect.equal
                                        (execution.EstimateContext receipt.session)
                                        estimate
                                        "repeated queries use the cache"

                                    Expect.equal reads 1 "estimate queries never reread files"

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "bind",
                                        source,
                                        SessionControl.Bind
                                            { BindingChange.empty with
                                                model = Some "replacement" },
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isNone
                                        (execution.EstimateContext receipt.session)
                                        "binding changes invalidate immediately"

                                    Expect.equal reads 1 "invalidating an estimate does not prepare another request"

                                    store.AdmitMessage(contentLimits, message directory "later" "new work")
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)

                                    Expect.isSome
                                        (execution.EstimateContext receipt.session)
                                        "the next request refreshes the cache"

                                    Expect.equal reads 2 "a new turn rereads the prefix"

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "cancel",
                                        source,
                                        SessionControl.Cancel,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    return
                                        Expect.isNone
                                            (execution.EstimateContext receipt.session)
                                            "a cancel boundary invalidates immediately"
                                })

                    }
                testCaseTask "ordinary failures cannot imitate typed dispatch decisions"
                <| fun () ->
                    task {
                        for detail in
                            [ "Request context changed before dispatch."
                              "Token budget cannot cover the next CallObservation." ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        let receipt =
                                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                        let configuration =
                                            { settings [] emptyModel with
                                                prefix = fun _ -> invalidOp detail }

                                        let execution = Execution(store, configuration)

                                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)

                                        let controls = store.Controls receipt.session |> ok
                                        Expect.isTrue controls.paused "a composition failure pauses the context"

                                        Expect.isFalse
                                            controls.budgetPaused
                                            "only an actual budget precondition pauses the budget"

                                        return Expect.isEmpty (store.Observations() |> ok) "no provider IO is claimed"
                                    })

                    }
                testCaseTask "one host round scans child reports once and standalone steps continue the scan"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let configuredLimits =
                                        { ExecutionLimits.defaults with
                                            maxSubagents = 129
                                            maxPendingInputs = 256
                                            maxOutputTokens = 128L }

                                    store.Configure configuredLimits

                                    let delegateDeclaration =
                                        { declaration with
                                            name = "delegate"
                                            contractKey = "delegate-v1" }

                                    let admission =
                                        { message directory "parent" "divide work" with
                                            binding =
                                                { binding directory with
                                                    tools = set [ "delegate" ] } }

                                    let parent = store.AdmitMessage(contentLimits, admission) |> ok

                                    let _, turn =
                                        store.BeginModelStep(
                                            (let requestFactsSource = request store directory parent

                                             { requestFactsSource with
                                                 facts =
                                                     { requestFactsSource.facts with
                                                         binding = admission.binding
                                                         tools = [ delegateDeclaration ] } }),
                                            now ()
                                        )
                                        |> ok

                                    let items =
                                        [ for index in 1..129 ->
                                              ModelItem.ToolCall
                                                  { providerCallId = string index
                                                    name = "delegate"
                                                    arguments = exact "{}" } ]

                                    let _, calls, _ =
                                        store.CommitTurn(
                                            { contentLimits with maxParts = 256 },
                                            turn.id,
                                            response items,
                                            (fun _ _ -> Ok(CallResources.execution None)),
                                            now ()
                                        )
                                        |> ok

                                    let children =
                                        calls
                                        |> List.map (fun call ->
                                            let _, observation = store.StartTool(call.id, now ()) |> ok

                                            let child =
                                                store.StartChild(
                                                    contentLimits,
                                                    call.id,
                                                    { definition = (exact "Produce a useful result.")
                                                      inputs = body "Selected context."
                                                      binding = call.binding
                                                      goal = false }
                                                )
                                                |> ok

                                            store.CompleteTool(
                                                contentLimits,
                                                observation.id,
                                                CallOutcome.Returned(Some(body "pending child")),
                                                now ()
                                            )
                                            |> ok
                                            |> ignore

                                            child)

                                    let last = List.last children
                                    let epoch = store.PresentationEpoch last |> ok |> Option.get
                                    store.RecordPresentation(contentLimits, last, epoch) |> ok
                                    let inputs = store.PendingInputs last |> ok

                                    let _, finished =
                                        store.BeginModelStep(
                                            (let requestFactsSource = request store directory parent

                                             { requestFactsSource with
                                                 facts =
                                                     { requestFactsSource.facts with
                                                         session = last
                                                         binding = admission.binding
                                                         tools = []
                                                         inputs = inputs |> List.map _.id }
                                                 conversation = Transcript.appendInputs [] inputs }),
                                            now ()
                                        )
                                        |> ok

                                    store.CommitTurn(
                                        contentLimits,
                                        finished.id,
                                        response [],
                                        (fun _ _ -> Error "No tools"),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let sessions = store.Sessions() |> ok

                                    for session in sessions do
                                        store.ApplyControl(
                                            contentLimits,
                                            session.id,
                                            "pause:" + SessionId.toText session.id,
                                            source,
                                            SessionControl.Pause,
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                    let candidates = store.SchedulingSessions() |> ok

                                    Expect.isFalse
                                        (List.contains last candidates)
                                        "the idle child needs only global report maintenance"

                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 3.0)
                                    let mutable visited = 0
                                    let mutable visitedSessions = Set.empty
                                    let mutable reportsBeforeCleanup = -1
                                    let mutable pendingBeforeCleanup = false
                                    let mutable current: Execution option = None

                                    let configuration =
                                        { settings [] emptyModel with
                                            limits = configuredLimits
                                            notify =
                                                function
                                                | RuntimeEvent.SessionChanged session when
                                                    not stop.IsCancellationRequested
                                                    ->
                                                    visited <- visited + 1
                                                    visitedSessions <- Set.add session visitedSessions

                                                    if visited = candidates.Length then
                                                        pendingBeforeCleanup <- current.Value.HasPendingWork

                                                        reportsBeforeCleanup <-
                                                            store.PendingInputs parent.session
                                                            |> ok
                                                            |> List.filter (fun input ->
                                                                input.kind = InputKind.Observation)
                                                            |> List.length

                                                        stop.Cancel()
                                                | _ -> () }

                                    let execution = Execution(store, configuration)
                                    current <- Some execution

                                    try
                                        do! execution.Run(stop.Token)
                                    with :? OperationCanceledException ->
                                        ()

                                    let reports () =
                                        store.PendingInputs parent.session
                                        |> ok
                                        |> List.filter (fun input -> input.kind = InputKind.Observation)

                                    Expect.equal
                                        visited
                                        candidates.Length
                                        "the test stops after one complete host round"

                                    Expect.equal
                                        visitedSessions
                                        (Set.ofList candidates)
                                        "the round visits each candidate once"

                                    Expect.equal
                                        reportsBeforeCleanup
                                        0
                                        "one round inspects the first 128 waiting children only"

                                    Expect.equal
                                        (reports ()).Length
                                        1
                                        "Run cleanup advances the next bounded report batch"

                                    Expect.isTrue
                                        pendingBeforeCleanup
                                        "the ready report beyond that batch keeps the host alive until cleanup"

                                    let resumed = Execution(store, configuration)
                                    let! awaited55 = resumed.Step(parent.session, CancellationToken.None)
                                    awaited55 |> ignore

                                    Expect.equal
                                        (reports ()).Length
                                        1
                                        "a standalone step does not duplicate the drained report"

                                    do! resumed.RunUntilIdle(parent.session, CancellationToken.None)

                                    return
                                        Expect.equal
                                            (reports ()).Length
                                            1
                                            "standalone idle driving does not duplicate a report"
                                })

                    }
                testCaseTask "complete reasoning takes precedence over streamed reasoning"
                <| fun () ->
                    task {
                        for complete in [ None; Some "complete summary" ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        let receipt =
                                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                        let model =
                                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                                              turn =
                                                fun context _ _ ->
                                                    context.stream
                                                        { session = context.session
                                                          turn = context.callId

                                                          reasoning = true
                                                          text = "partial summary" }

                                                    Task.FromResult(
                                                        CallOutcome.Returned
                                                            { response [] with
                                                                visibleReasoning = complete }
                                                    ) }

                                        do!
                                            Execution(store, settings [] model)
                                                .RunUntilIdle(receipt.session, CancellationToken.None)


                                        let recorded =
                                            store.Observations()
                                            |> ok
                                            |> List.choose (fun observation ->
                                                match observation.outcome with
                                                | Some(CallOutcome.Returned(InvocationOutput.Model response)) ->
                                                    response.visibleReasoning
                                                | _ -> None)

                                        return
                                            Expect.equal
                                                recorded
                                                [ complete |> Option.defaultValue "partial summary" ]
                                                "streamed reasoning fills only a missing complete summary"
                                    })

                    }
                testCaseTask "captured subscriptions neither consume nor require execution capacity"
                <| fun () ->
                    task {
                        for subscriptionFirst in [ false; true ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        let busy, waiting, queued, queuedCall, waitingCall =
                                            use staging = Store.openDirectory directory |> ok

                                            let busy, _ =
                                                prepareSession staging directory "busy" [ toolCall "busy" ] None

                                            let waiting, calls =
                                                prepareSessionWithResources
                                                    staging
                                                    directory
                                                    "subscription"
                                                    [ toolCall "observe" ]
                                                    CallResources.subscription

                                            let queued, queuedCalls =
                                                prepareSession staging directory "queued" [ toolCall "queued" ] None

                                            busy, waiting, queued, queuedCalls.Head, calls.Head

                                        use store = Store.openDirectory directory |> ok

                                        let saved =
                                            store.Calls()
                                            |> ok
                                            |> List.map fst
                                            |> List.find (fun call -> call.id = waitingCall.id)

                                        Expect.equal
                                            saved.resources
                                            CallResources.subscription
                                            "classification survives a store reopen"

                                        let release = gates ()
                                        let mutable entered = 0

                                        let adapter =
                                            tool
                                                // Dispatch prepares the Call again; its resources must not replace the stored classification.
                                                (fun _ _ -> Ok(CallResources.execution None))
                                                (fun _ _ token ->
                                                    task {
                                                        Interlocked.Increment(&entered) |> ignore
                                                        do! release.Task.WaitAsync token
                                                        return CallOutcome.Returned None
                                                    })

                                        let configuration =
                                            { settings [ adapter ] emptyModel with
                                                limits =
                                                    { ExecutionLimits.defaults with
                                                        maxRunningCalls = 1 } }

                                        let execution = Execution(store, configuration)
                                        let first, second = if subscriptionFirst then waiting, busy else busy, waiting

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            (pump execution first (fun () ->
                                                                Volatile.Read(&entered) = 1))


                                                        do!
                                                            (pump execution second (fun () ->
                                                                Volatile.Read(&entered) = 2))


                                                        let! awaited60 =
                                                            execution.Step(queued, CancellationToken.None)

                                                        awaited60 |> ignore

                                                        Expect.equal
                                                            entered
                                                            2
                                                            "scheduler keeps ordinary work queued at capacity"

                                                        Expect.isError
                                                            (store.StartTool(queuedCall.id, now ()))
                                                            "store admission enforces the same capacity"

                                                        release.SetResult()

                                                        for session in [ first; second; queued ] do
                                                            do!
                                                                execution.RunUntilIdle(
                                                                    session,
                                                                    CancellationToken.None
                                                                )


                                                        return
                                                            Expect.equal
                                                                entered
                                                                3
                                                                "ordinary work proceeds after its slot is released"
                                                    })
                                                (fun () ->
                                                    task {
                                                        release.TrySetResult() |> ignore
                                                        return! execution.Drain()
                                                    }))
                                    })

                    }
                testCaseTask "independent work overlaps while work sharing an exclusion key waits"
                <| fun () ->
                    task {
                        for key in [ None; Some "resource" ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok
                                        let session, _ = prepare store directory [ toolCall "a"; toolCall "b" ] key
                                        let release = gates ()
                                        let mutable entered = 0

                                        let adapter =
                                            tool (fun _ _ -> Ok(CallResources.execution key)) (fun _ _ token ->
                                                task {
                                                    Interlocked.Increment(&entered) |> ignore
                                                    do! release.Task.WaitAsync token
                                                    return CallOutcome.Returned(Some(body "done"))
                                                })

                                        let configuration =
                                            { settings [ adapter ] emptyModel with
                                                limits =
                                                    { ExecutionLimits.defaults with
                                                        maxRunningCalls = 2 } }

                                        let execution = Execution(store, configuration)
                                        let expected = if key.IsNone then 2 else 1

                                        do! (pump execution session (fun () -> Volatile.Read(&entered) >= expected))


                                        for _ in 1..3 do
                                            let! awaited64 = execution.Step(session, CancellationToken.None)
                                            awaited64 |> ignore

                                        Expect.equal
                                            entered
                                            expected
                                            "the second shared-key action cannot enter before the first returns"

                                        release.SetResult()
                                        do! execution.RunUntilIdle(session, CancellationToken.None)
                                        return Expect.equal entered 2 "both actions eventually execute"
                                    })

                    }
                testCaseTask "timed-out physical work and newly dispatched work share one capacity limit"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let oldSession, oldCalls =
                                        prepare store directory [ toolCall "a"; toolCall "b"; toolCall "c" ] None

                                    let newSession, newCalls =
                                        prepareSession
                                            store
                                            directory
                                            "second"
                                            [ toolCall "d"; toolCall "e"; toolCall "f"; toolCall "g" ]
                                            None

                                    let oldPhysical =
                                        TaskCompletionSource<CallOutcome<AgentContent option>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let newPhysical =
                                        TaskCompletionSource<CallOutcome<AgentContent option>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    use dispatch = new ManualResetEventSlim(false)
                                    let mutable newEntered = 0

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun context _ _ ->
                                            if context.session = oldSession then
                                                oldPhysical.Task
                                            else
                                                // Adapter preparation can wait before it returns the physical Task.
                                                dispatch.Wait()
                                                Interlocked.Increment(&newEntered) |> ignore
                                                newPhysical.Task)

                                    let configuration =
                                        { settings [ adapter ] emptyModel with
                                            operationTimeout = TimeSpan.FromMilliseconds 50.0
                                            limits =
                                                { ExecutionLimits.defaults with
                                                    maxRunningCalls = 4 } }

                                    let execution = Execution(store, configuration)

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        (pump execution oldSession (fun () ->
                                                            oldCalls
                                                            |> List.forall (fun call ->
                                                                store.CallState call.id |> ok = CallState.Blocked)))

                                                    do! execution.Drain()

                                                    let! awaited68 =
                                                        execution.Step(newSession, CancellationToken.None)

                                                    awaited68 |> ignore

                                                    let dispatched =
                                                        newCalls
                                                        |> List.filter (fun call ->
                                                            store.CallState call.id |> ok = CallState.Running)

                                                    Expect.equal
                                                        dispatched.Length
                                                        1
                                                        "three unfinished old tasks leave one slot even before the new adapter returns its Task"

                                                    dispatch.Set()

                                                    do!
                                                        (pump execution newSession (fun () ->
                                                            Volatile.Read(&newEntered) = 1))

                                                    oldPhysical.SetResult(CallOutcome.Returned None)
                                                    newPhysical.SetResult(CallOutcome.Returned None)

                                                    do! execution.RunUntilIdle(newSession, CancellationToken.None)


                                                    return
                                                        Expect.equal
                                                            newEntered
                                                            4
                                                            "physical completion releases slots for every queued Call"
                                                })
                                            (fun () ->
                                                task {
                                                    dispatch.Set()
                                                    oldPhysical.TrySetResult(CallOutcome.Returned None) |> ignore
                                                    newPhysical.TrySetResult(CallOutcome.Returned None) |> ignore
                                                    return! execution.Drain()
                                                }))
                                })

                    }
                testCaseTask "a late physical failure is reported and a late ledger failure stops scheduling"
                <| fun () ->
                    task {
                        for ledger in [ false; true ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok
                                        let session, calls = prepare store directory [ toolCall "a" ] None

                                        let physical =
                                            TaskCompletionSource<CallOutcome<AgentContent option>>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            )

                                        let problems = Collections.Concurrent.ConcurrentQueue<string>()

                                        let configuration =
                                            { settings
                                                  [ tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                                        physical.Task) ]
                                                  emptyModel with
                                                operationTimeout = TimeSpan.FromMilliseconds 50.0
                                                notify =
                                                    function
                                                    | RuntimeEvent.Problem(_, text) -> problems.Enqueue text
                                                    | _ -> ()
                                                limits = ExecutionLimits.defaults }

                                        let execution = Execution(store, configuration)

                                        do!
                                            (pump execution session (fun () ->
                                                store.CallState calls.Head.id |> ok = CallState.Blocked))


                                        physical.SetException(
                                            if ledger then
                                                StoreFailure(IOException "ledger lost") :> exn
                                            else
                                                IOException "disk vanished"
                                        )

                                        let step () =
                                            task {
                                                let! _ = execution.Step(session, CancellationToken.None)
                                                return ()
                                            }

                                        if ledger then
                                            do!
                                                (Galatea.TestSupport.throwsTask<exn>
                                                    step
                                                    "a late ledger failure remains fatal")
                                        else
                                            do! step ()

                                            Expect.isTrue
                                                (problems |> Seq.exists (fun text -> text.Contains "disk vanished"))
                                                "the late failure reaches the Session as evidence"

                                        return! execution.Drain()
                                    })

                    }
                testCaseTask "provider capacity includes timed-out physical turns across Sessions"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let first =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let second =
                                        store.AdmitMessage(
                                            contentLimits,
                                            { message directory "second" "work" with
                                                selector = "second" }
                                        )
                                        |> ok

                                    let physical =
                                        TaskCompletionSource<CallOutcome<TurnResponse>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let mutable entered = 0

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                                          turn =
                                            fun context _ _ ->
                                                Interlocked.Increment(&entered) |> ignore

                                                if context.session = first.session then
                                                    physical.Task
                                                else
                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                    let configuration =
                                        { settings [] model with
                                            operationTimeout = TimeSpan.FromMilliseconds 50.0
                                            limits =
                                                { ExecutionLimits.defaults with
                                                    maxRunningCalls = 4
                                                    maxProviderTurns = 1 } }

                                    let execution = Execution(store, configuration)

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        (pump execution first.session (fun () ->
                                                            store.Calls()
                                                            |> ok
                                                            |> List.exists (fun (call, state) ->
                                                                call.session = first.session
                                                                && call.target = CallTarget.Model
                                                                && state = CallState.Settled)))

                                                    do! execution.Drain()

                                                    let! awaited78 =
                                                        execution.Step(second.session, CancellationToken.None)

                                                    awaited78 |> ignore

                                                    Expect.isEmpty
                                                        (store.Calls()
                                                         |> ok
                                                         |> List.filter (fun (call, _) ->
                                                             call.session = second.session))
                                                        "a completed timeout does not free provider IO capacity"

                                                    Expect.equal
                                                        (Volatile.Read(&entered))
                                                        1
                                                        "the second provider has not been called"

                                                    physical.SetResult(CallOutcome.Returned(response []))

                                                    do!
                                                        (pump execution second.session (fun () ->
                                                            Volatile.Read(&entered) = 2))


                                                    return!
                                                        execution.RunUntilIdle(second.session, CancellationToken.None)

                                                })
                                            (fun () ->
                                                task {
                                                    physical.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                                                    return! execution.Drain()
                                                }))
                                })

                    }
                testCaseTask "model budget settles merged streamed and final usage"
                <| fun () ->
                    task {
                        for input in [ 20L; 20_000L ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        let receipt =
                                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                        let model =
                                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                                              turn =
                                                fun context _ _ ->
                                                    context.observeUsage
                                                        { ModelUsage.unknown with
                                                            inputTokens = Some input }

                                                    Task.FromResult(
                                                        CallOutcome.Returned
                                                            { response [] with
                                                                usage =
                                                                    { ModelUsage.unknown with
                                                                        outputTokens = Some 5L } }
                                                    ) }

                                        let configuration =
                                            { settings [] model with
                                                limits =
                                                    { ExecutionLimits.defaults with
                                                        maxOutputTokens = 32L } }

                                        do!
                                            Execution(store, configuration)
                                                .RunUntilIdle(receipt.session, CancellationToken.None)

                                        let completed = store.Observations() |> ok |> List.exactlyOne

                                        Expect.equal
                                            completed.usage.inputTokens
                                            (Some input)
                                            "streamed input usage is preserved"

                                        Expect.equal
                                            completed.usage.outputTokens
                                            (Some 5L)
                                            "final output usage is preserved"

                                        return
                                            Expect.equal
                                                (store.BudgetUsage receipt.session |> ok)
                                                (input + 5L)
                                                "the merged usage replaces the reservation whether below or above the estimate"
                                    })

                    }
                testCaseTask "new guidance waits for all initial tool results while siblings run in parallel"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let session, calls =
                                        prepare
                                            store
                                            directory
                                            [ toolCall "fast"; toolCall "slow"; toolCall "failure" ]
                                            None

                                    let fast = gates ()
                                    let slow = gates ()
                                    let entered = Collections.Concurrent.ConcurrentDictionary<string, bool>()
                                    let requests = Collections.Concurrent.ConcurrentQueue<TurnRequest>()

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun context _ token ->
                                            task {
                                                let call = calls |> List.find (fun call -> call.id = context.callId)

                                                let id =
                                                    match call.target with
                                                    | CallTarget.Tool(_, Some id) -> id
                                                    | _ -> failtest "native call"

                                                entered[id] <- true

                                                match id with
                                                | "fast" ->
                                                    do! fast.Task.WaitAsync token
                                                    return CallOutcome.Returned(Some(body "fast result"))
                                                | "slow" ->
                                                    do! slow.Task.WaitAsync token
                                                    return CallOutcome.Returned(Some(body "slow result"))
                                                | _ ->
                                                    return
                                                        CallOutcome.Failed(Problem.create (body "observed failure"))
                                            })

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ request _ ->
                                                    requests.Enqueue request
                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                    let configuration =
                                        { settings [ adapter ] model with
                                            limits =
                                                { ExecutionLimits.defaults with
                                                    maxRunningCalls = 2 } }

                                    let execution = Execution(store, configuration)

                                    let results () =
                                        store.PendingInputs session
                                        |> ok
                                        |> List.choose (fun input ->
                                            match input.kind with
                                            | InputKind.ToolResult id -> Some id
                                            | _ -> None)

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        pump execution session (fun () ->
                                                            entered.ContainsKey "fast" && entered.ContainsKey "slow")


                                                    let guidance =
                                                        store.AdmitMessage(
                                                            contentLimits,
                                                            message directory "during" "new guidance"
                                                        )
                                                        |> ok

                                                    fast.SetResult()

                                                    do!
                                                        pump execution session (fun () ->
                                                            Set.ofList (results ()) = set [ "fast"; "failure" ])


                                                    Expect.equal
                                                        requests.Count
                                                        0
                                                        "neither guidance nor a completed sibling bypasses the slow tool"

                                                    Expect.isTrue
                                                        (store.PendingInputs session
                                                         |> ok
                                                         |> List.exists (fun input -> input.id = guidance.entry))
                                                        "guidance is saved and remains unconsumed"

                                                    let denied =
                                                        store.BeginModelStep(request store directory guidance, now ())

                                                    match denied with
                                                    | Error reason ->
                                                        Expect.stringContains
                                                            (DispatchError.message reason)
                                                            "initial result"
                                                            "the transaction enforces the same barrier"
                                                    | Ok _ -> failtest "model admission bypassed an outstanding tool"

                                                    slow.SetResult()

                                                    do! execution.RunUntilIdle(session, CancellationToken.None)


                                                    Expect.equal
                                                        requests.Count
                                                        1
                                                        "all results and guidance enter one next request"

                                                    let next = requests.ToArray()[0]

                                                    let ids =
                                                        next.conversation
                                                        |> List.choose (function
                                                            | TranscriptItem.ToolResult(id, _) -> Some id
                                                            | _ -> None)

                                                    Expect.equal
                                                        (Set.ofList ids)
                                                        (set [ "fast"; "slow"; "failure" ])
                                                        "one result for each native call"

                                                    Expect.equal
                                                        ids.Length
                                                        3
                                                        "no synthetic pending or duplicate results"

                                                    Expect.isTrue
                                                        (Context.closed next.conversation)
                                                        "complete native pairing"

                                                    return
                                                        Expect.isTrue
                                                            (next.conversation
                                                             |> List.exists (function
                                                                 | TranscriptItem.Input(InputSource.User, value) ->
                                                                     Content.preview value = "new guidance"
                                                                 | _ -> false))
                                                            "the next model sees newly saved guidance"
                                                })
                                            (fun () ->
                                                task {
                                                    fast.TrySetResult() |> ignore
                                                    slow.TrySetResult() |> ignore
                                                    return! execution.Drain()
                                                }))
                                })

                    }
                testCaseTask "capacity admission rotates across Sessions and fills available slots"
                <| fun () ->
                    task {
                        for capacity in [ 1; 3 ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        let first, _ =
                                            prepareSession
                                                store
                                                directory
                                                "first"
                                                [ toolCall "a"; toolCall "b"; toolCall "c" ]
                                                None

                                        let second, _ =
                                            prepareSession
                                                store
                                                directory
                                                "second"
                                                [ toolCall "d"; toolCall "e"; toolCall "f" ]
                                                None

                                        let entries =
                                            Collections.Concurrent.ConcurrentQueue<
                                                SessionId * TaskCompletionSource<unit>
                                             >()

                                        let adapter =
                                            tool (fun _ _ -> Ok(CallResources.execution None)) (fun context _ token ->
                                                task {
                                                    let release = gates ()
                                                    entries.Enqueue(context.session, release)
                                                    do! release.Task.WaitAsync token
                                                    return CallOutcome.Returned None
                                                })

                                        let configuration =
                                            { settings [ adapter ] emptyModel with
                                                limits =
                                                    { ExecutionLimits.defaults with
                                                        maxRunningCalls = capacity } }

                                        let execution = Execution(store, configuration)
                                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                        let running = execution.Run stop.Token

                                        let awaitCount count =
                                            task {
                                                return!
                                                    task {
                                                        while entries.Count < count do
                                                            do! Task.Delay(5, stop.Token)
                                                    }

                                            }

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! awaitCount capacity

                                                        if capacity = 3 then
                                                            let owners = entries.ToArray() |> Array.map fst

                                                            Expect.isTrue
                                                                (Array.contains first owners
                                                                 && Array.contains second owners)
                                                                "one Session cannot fill all shared slots"

                                                        for index in 0..5 do
                                                            do! awaitCount (index + 1)
                                                            let _, release = entries.ToArray()[index]
                                                            release.TrySetResult() |> ignore

                                                        if capacity = 1 then
                                                            let owners = entries.ToArray() |> Array.map fst

                                                            for index in 1..5 do
                                                                Expect.notEqual
                                                                    owners[index]
                                                                    owners[index - 1]
                                                                    "the previously served Session goes behind its peer"

                                                            return ()
                                                    })
                                                (fun () ->
                                                    task {
                                                        stop.Cancel()
                                                        return! running
                                                    }))
                                    })

                    } ]
          testList
              "integration"
              [ testCaseTask "failure accounting uses execution evidence and survives restart"
                <| fun () ->
                    task {
                        for evidence in
                            [ ExecutionEvidence.NotStarted
                              ExecutionEvidence.Started
                              ExecutionEvidence.Unknown ] do
                            for reported in [ false; true ] do
                                for outcome in [ CallOutcome.Refused; CallOutcome.Failed; CallOutcome.Indeterminate ] do
                                    do!
                                        temporary (fun directory ->
                                            task {
                                                let error =
                                                    { ProviderError.create ProviderErrorKind.Unavailable with
                                                        status = Some 503
                                                        code = Some "server_error"
                                                        requestId = Some "req_accounting"
                                                        retryAfter = Some(TimeSpan.FromSeconds 2.0) }

                                                let problem = Problem.provider error evidence (body "provider failed")

                                                let expected, session =
                                                    use store = Store.openDirectory directory |> ok

                                                    let receipt =
                                                        store.AdmitMessage(
                                                            contentLimits,
                                                            message directory "evidence" "work"
                                                        )
                                                        |> ok

                                                    let _, started =
                                                        store.BeginModelStep(request store directory receipt, now ())
                                                        |> ok

                                                    let reserved = store.BudgetUsage receipt.session |> ok

                                                    if reported then
                                                        store.ObserveUsage(
                                                            started.id,
                                                            { ModelUsage.unknown with
                                                                outputTokens = Some 3L }
                                                        )
                                                        |> ok
                                                        |> ignore

                                                    store.FailTurn(started.id, outcome problem, now ()) |> ok |> ignore

                                                    let expected =
                                                        if evidence = ExecutionEvidence.NotStarted && not reported then
                                                            0L
                                                        else
                                                            max reserved (if reported then 3L else 0L)

                                                    Expect.equal
                                                        (store.BudgetUsage receipt.session |> ok)
                                                        expected
                                                        "only proven unexecuted and uncharged work releases its reservation"

                                                    expected, receipt.session

                                                use reopened = Store.openDirectory directory |> ok

                                                Expect.equal
                                                    (reopened.BudgetUsage session |> ok)
                                                    expected
                                                    "restart preserves the charge"

                                                let saved = (reopened.Observations() |> ok |> List.exactlyOne).outcome

                                                match saved with
                                                | Some(CallOutcome.Refused saved)
                                                | Some(CallOutcome.Failed saved)
                                                | Some(CallOutcome.Indeterminate saved) ->
                                                    return
                                                        Expect.equal
                                                            saved
                                                            problem
                                                            "structured failure survives persistence"
                                                | other -> return failtestf "Unexpected persisted outcome %A" other
                                            })

                    }
                testCaseTask "only a confirmed context rejection requests compaction"
                <| fun () ->
                    task {
                        for kind in [ ProviderErrorKind.ContextLimit; ProviderErrorKind.RequestTooLarge ] do
                            for evidence in
                                [ ExecutionEvidence.NotStarted
                                  ExecutionEvidence.Started
                                  ExecutionEvidence.Unknown ] do
                                do!
                                    temporary (fun directory ->
                                        task {
                                            use store = Store.openDirectory directory |> ok

                                            let receipt =
                                                store.AdmitMessage(contentLimits, message directory "size" "work")
                                                |> ok

                                            let _, started =
                                                store.BeginModelStep(request store directory receipt, now ()) |> ok

                                            let problem =
                                                Problem.provider
                                                    (ProviderError.create kind)
                                                    evidence
                                                    (body "size limit")

                                            store.FailTurn(started.id, CallOutcome.Refused problem, now ())
                                            |> ok
                                            |> ignore

                                            let controls = store.Controls receipt.session |> ok

                                            let expected =
                                                kind = ProviderErrorKind.ContextLimit
                                                && evidence = ExecutionEvidence.NotStarted

                                            Expect.equal
                                                controls.compactRequested
                                                expected
                                                "byte limits and late failures do not request input compaction"

                                            return
                                                Expect.equal
                                                    controls.paused
                                                    (not expected)
                                                    "other failures wait for explicit recovery"
                                        })

                    }
                testCaseTask "a model refusal cannot erase observed usage reservations"
                <| fun () ->
                    task {
                        for input, output in [ None, None; Some 50000L, None; Some 50000L, Some 60000L ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok

                                        let receipt =
                                            store.AdmitMessage(contentLimits, message directory "usage" "work") |> ok

                                        let _, started =
                                            store.BeginModelStep(request store directory receipt, now ()) |> ok

                                        let reserved = store.BudgetUsage receipt.session |> ok

                                        let usage =
                                            { ModelUsage.unknown with
                                                inputTokens = input
                                                outputTokens = output }

                                        store.ObserveUsage(started.id, usage) |> ok |> ignore

                                        store.FailTurn(
                                            started.id,
                                            CallOutcome.Refused(
                                                Problem.create (body "Provider rejected the remaining response.")
                                            ),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let expected =
                                            max reserved (Option.defaultValue 0L input + Option.defaultValue 0L output)

                                        Expect.equal
                                            (store.BudgetUsage receipt.session |> ok)
                                            expected
                                            "a refusal does not erase reported consumption or its reservation"

                                        return
                                            Expect.equal
                                                (store.Observations() |> ok |> List.exactlyOne).usage
                                                usage
                                                "reported usage remains inspectable"
                                    })

                    }
                testCaseTask "local child delivery requires a parent assignment"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let session, _ = prepare store directory [] None
                                    let model, _ = store.Calls() |> ok |> List.exactlyOne
                                    let observations = store.Observations() |> ok

                                    Expect.isError
                                        (store.Transact(fun transaction ->
                                            ChildMessages.sendNotice
                                                transaction
                                                session
                                                model.id
                                                "invalid-root"
                                                (body "reply")))
                                        "a root has no parent destination"

                                    return
                                        Expect.equal
                                            (store.Observations() |> ok)
                                            observations
                                            "local insertion never schedules execution"
                                })

                    }

                testCaseTask "a late unknown read result cannot schedule another execution after cancellation"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let session, calls = prepare store directory [ toolCall "read" ] None
                                    let _, observation = store.StartTool(calls.Head.id, now ()) |> ok

                                    store.ApplyControl(
                                        contentLimits,
                                        session,
                                        "cancel",
                                        source,
                                        SessionControl.Cancel,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let outcome =
                                        CallOutcome.Indeterminate(Problem.create (body "late unknown result"))

                                    store.CompleteTool(contentLimits, observation.id, outcome, now ())
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.CallState calls.Head.id |> ok)
                                        CallState.Blocked
                                        "unknown effect remains inspectable without a queued retry"

                                    return
                                        Expect.isEmpty
                                            (store.ReadyTools(session) |> ok)
                                            "cancelled read cannot dispatch again"
                                })

                    }
                testCaseTask
                    "cancel preserves native pairs without waking old work or losing results to a cancelled turn"
                <| fun () ->
                    task {
                        for phase in [ "queued"; "running"; "in-flight-result" ] do
                            do!
                                temporary (fun directory ->
                                    task {
                                        use store = Store.openDirectory directory |> ok
                                        let session, calls = prepare store directory [ toolCall "native" ] None

                                        let work =
                                            if phase = "queued" then
                                                None
                                            else
                                                Some(store.StartTool(calls.Head.id, now ()) |> ok |> snd)

                                        let mutable reading = None

                                        if phase = "in-flight-result" then
                                            store.CompleteTool(
                                                contentLimits,
                                                work.Value.id,
                                                CallOutcome.Returned(Some(body "observed result")),
                                                now ()
                                            )
                                            |> ok
                                            |> ignore

                                            let history, envelopes = store.Conversation(session, contentLimits) |> ok
                                            let inputs = store.PendingInputs session |> ok

                                            let request =
                                                { facts =
                                                    { session = session
                                                      purpose = ModelPurpose.Respond
                                                      imageDetailPolicy = ImageDetailPolicy.PerImage
                                                      binding = binding directory
                                                      prefix = body "instructions"
                                                      prefixDigest = "prefix"
                                                      tools = [ declaration ]
                                                      inputs = inputs |> List.map _.id }
                                                  conversation = Transcript.appendInputs history inputs
                                                  envelopes = envelopes }

                                            reading <- Some(store.BeginModelStep(request, now ()) |> ok |> snd)

                                        store.ApplyControl(
                                            contentLimits,
                                            session,
                                            "cancel",
                                            source,
                                            SessionControl.Cancel,
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        if phase = "queued" then
                                            let refused =
                                                store.Observations()
                                                |> ok
                                                |> List.find (fun record -> record.id = calls.Head.id)

                                            Expect.isNone
                                                refused.startedAt
                                                "cancellation cannot invent an external start"

                                            Expect.isSome refused.completedAt "the refusal is a saved observation"

                                        if phase = "running" then
                                            store.CompleteTool(
                                                contentLimits,
                                                work.Value.id,
                                                CallOutcome.Returned(Some(body "late result")),
                                                now ()
                                            )
                                            |> ok
                                            |> ignore

                                        reading
                                        |> Option.iter (fun observation ->
                                            store.CommitTurn(
                                                contentLimits,
                                                observation.id,
                                                response [],
                                                (fun _ _ -> Error "no tools"),
                                                now ()
                                            )
                                            |> ok
                                            |> ignore)

                                        Expect.isFalse
                                            (store.HasUsefulInput session |> ok)
                                            "cancelled results are not a reason to dispatch"

                                        let mutable turns = 0

                                        let model =
                                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                                              turn =
                                                fun _ request _ ->
                                                    turns <- turns + 1

                                                    Expect.isTrue
                                                        (Context.closed request.conversation)
                                                        "new guidance has complete native pairs"

                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                        let execution = Execution(store, settings [] model)
                                        do! execution.RunUntilIdle(session, CancellationToken.None)
                                        Expect.equal turns 0 "cancellation never resumes old work"

                                        store.AdmitMessage(contentLimits, message directory "new" "new task")
                                        |> ok
                                        |> ignore

                                        do! execution.RunUntilIdle(session, CancellationToken.None)
                                        return Expect.equal turns 1 "new guidance can safely start another turn"
                                    })

                    }
                testCaseTask "cancelled model output retains usage and cannot create actions"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    let call, observation =
                                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                                    let boundary =
                                        store.ApplyControl(
                                            contentLimits,
                                            receipt.session,
                                            "cancel",
                                            source,
                                            SessionControl.Cancel,
                                            now ()
                                        )
                                        |> ok

                                    let completed, children, replies =
                                        store.CommitTurn(
                                            contentLimits,
                                            observation.id,
                                            { response [ toolCall "forbidden"; ModelItem.Text(body "late reply") ] with
                                                visibleReasoning = None
                                                stopReason = StopReason.ContextLimit },
                                            (fun _ _ -> failtest "cancelled response must not bind a tool"),
                                            now ()
                                        )
                                        |> ok

                                    Expect.isGreaterThan
                                        completed.position
                                        boundary.position
                                        "known response is recorded after the boundary"

                                    Expect.isEmpty children "no late action is admitted"
                                    Expect.isEmpty replies "cancelled text is not published"
                                    let controls = store.Controls receipt.session |> ok

                                    Expect.isFalse
                                        controls.compactRequested
                                        "cancelled context stop cannot request compaction"

                                    Expect.equal
                                        controls.outputRepairs
                                        0
                                        "cancelled response cannot charge the next task's repair cap"

                                    Expect.equal
                                        (store.Calls() |> ok)
                                        [ call, CallState.Settled ]
                                        "cancelled model is settled rather than blocked"

                                    Expect.equal
                                        (store.BudgetUsage receipt.session |> ok)
                                        15L
                                        "known usage remains charged"

                                    Expect.equal
                                        (store.SessionState receipt.session |> ok)
                                        SessionState.Stopped
                                        "cancellation retains a visible stop without starting new work"

                                    let history, _ = store.Conversation(receipt.session, contentLimits) |> ok
                                    Expect.isEmpty history "cancelled output cannot leave an unpaired native tool call"

                                    store.AdmitMessage(contentLimits, message directory "later" "new task")
                                    |> ok
                                    |> ignore

                                    return
                                        Expect.equal
                                            (store.SessionState receipt.session |> ok)
                                            SessionState.Runnable
                                            "a later message can start fresh work"
                                })

                    }
                testCaseTask "budget reservations are atomic and missing usage remains charged"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "budget",
                                        source,
                                        SessionControl.Budget 1L,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isError
                                        (store.BeginModelStep(request store directory receipt, now ()))
                                        "insufficient budget prevents provider IO"

                                    Expect.equal
                                        (store.BeginModelStep(request store directory receipt, now ()))
                                        (Error DispatchError.BudgetInsufficient)
                                        "the scheduler receives the budget precondition without parsing its message"

                                    Expect.isEmpty
                                        (store.Observations() |> ok)
                                        "failed reservation leaves no running observation"

                                    do!
                                        Execution(store, settings [] emptyModel)
                                            .RunUntilIdle(receipt.session, CancellationToken.None)

                                    let paused = store.Controls receipt.session |> ok

                                    Expect.isTrue
                                        paused.budgetPaused
                                        "the typed budget precondition pauses provider scheduling"

                                    Expect.isFalse paused.paused "budget exhaustion does not pause context composition"

                                    Expect.isEmpty
                                        (store.Observations() |> ok)
                                        "a scheduler reservation failure also rolls back"

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "raise",
                                        source,
                                        SessionControl.Budget 100_000L,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let call, observation =
                                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                                    let reserved = store.BudgetUsage receipt.session |> ok

                                    Expect.isGreaterThan
                                        reserved
                                        8192L
                                        "reservation includes prompt and output allowance"

                                    store.FailTurn(
                                        observation.id,
                                        CallOutcome.Indeterminate(Problem.create (body "connection lost")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.BudgetUsage receipt.session |> ok)
                                        reserved
                                        "unknown usage retains the reservation"

                                    Expect.isError
                                        (store.StartTool(call.id, now ()))
                                        "unknown model work is not replayed"

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let fresh, observation =
                                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                                    Expect.notEqual fresh.id call.id "resume composes a fresh operation"
                                    Expect.isSome observation.startedAt "fresh operation records its start"

                                    return
                                        Expect.equal
                                            (store.BudgetUsage receipt.session |> ok)
                                            (2L * reserved)
                                            "a new request reserves additional capacity"
                                })

                    }

                testCaseTask "unknown tool results retain pairing without replay or blocking a new action"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let session, calls =
                                        prepare
                                            store
                                            directory
                                            [ toolCall "unknown"; toolCall "sibling" ]
                                            (Some "shared-resource")

                                    let executed = ResizeArray<string>()

                                    let adapter =
                                        tool
                                            (fun _ _ -> Ok(CallResources.execution (Some "shared-resource")))
                                            (fun context _ _ ->
                                                let name =
                                                    if context.callId = calls.Head.id then "unknown"
                                                    elif context.callId = calls[1].id then "sibling"
                                                    else "inspect"

                                                executed.Add name

                                                if name = "unknown" then
                                                    Task.FromResult(
                                                        CallOutcome.Indeterminate(
                                                            Problem.create (body "External outcome is unknown.")
                                                        )
                                                    )
                                                else
                                                    Task.FromResult(CallOutcome.Returned None))

                                    let mutable turns = 0

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ request _ ->
                                                    turns <- turns + 1

                                                    let results =
                                                        request.conversation
                                                        |> List.choose (function
                                                            | TranscriptItem.ToolResult(id, _) -> Some id
                                                            | _ -> None)

                                                    Expect.equal
                                                        (results |> List.filter ((=) "unknown") |> List.length)
                                                        1
                                                        "unknown action retains one result"

                                                    Expect.contains
                                                        results
                                                        "sibling"
                                                        "sibling result reaches the same request"

                                                    Task.FromResult(
                                                        CallOutcome.Returned(
                                                            response (if turns = 1 then [ toolCall "inspect" ] else [])
                                                        )
                                                    ) }

                                    let execution = Execution(store, settings [ adapter ] model)
                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                    do! execution.RunUntilIdle(session, stop.Token)

                                    Expect.equal
                                        (Seq.toList executed)
                                        [ "unknown"; "sibling"; "inspect" ]
                                        "unknown action is not replayed and does not block a new inspection"

                                    return
                                        Expect.equal
                                            (store.CallState calls.Head.id |> ok)
                                            CallState.Blocked
                                            "original uncertainty stays inspectable"
                                })

                    }
                testCaseTask "restart refuses queued tools and retains unknown outcomes until explicit resume"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    let session, calls =
                                        use original = Store.openDirectory directory |> ok

                                        let session, calls =
                                            prepare original directory [ toolCall "started"; toolCall "queued" ] None

                                        original.StartTool(calls.Head.id, now ()) |> ok |> ignore
                                        session, calls

                                    use store = Store.openDirectory directory |> ok
                                    let mutable executed = 0
                                    let observed = ResizeArray<TurnRequest>()

                                    let adapter =
                                        tool (fun _ _ -> Ok(CallResources.execution None)) (fun _ _ _ ->
                                            executed <- executed + 1
                                            Task.FromResult(CallOutcome.Returned None))

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ request _ ->
                                                    observed.Add request
                                                    Task.FromResult(CallOutcome.Returned(response [])) }

                                    let execution = Execution(store, settings [ adapter ] model)
                                    execution.Recover()
                                    Expect.isTrue (store.Controls session |> ok).paused "restart suspends the Session"

                                    Expect.equal
                                        (store.CallState calls.Head.id |> ok)
                                        CallState.Blocked
                                        "started effect remains unknown"

                                    Expect.equal
                                        (store.CallState calls[1].id |> ok)
                                        CallState.Settled
                                        "queued action is refused"

                                    store.AdmitMessage(
                                        contentLimits,
                                        message directory "guidance" "Inspect before taking another action."
                                    )
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(session, CancellationToken.None)
                                    Expect.equal executed 0 "neither external action is replayed"
                                    Expect.isEmpty observed "guidance alone does not resume interrupted execution"

                                    store.ApplyControl(
                                        contentLimits,
                                        session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(session, CancellationToken.None)
                                    Expect.equal executed 0 "resume composes a new request without replay"
                                    let request = observed |> Seq.exactlyOne

                                    let results =
                                        request.conversation
                                        |> List.choose (function
                                            | TranscriptItem.ToolResult(id, _) -> Some id
                                            | _ -> None)

                                    Expect.equal
                                        (Set.ofList results)
                                        (set [ "started"; "queued" ])
                                        "both native calls have exactly one initial result"

                                    Expect.equal results.Length 2 "results are not duplicated"

                                    return
                                        Expect.equal
                                            (store.Observations()
                                             |> ok
                                             |> List.filter (fun observation -> observation.id = calls[1].id))
                                                .Length
                                            0
                                            "queued refusal does not invent an execution"
                                })

                    }
                testCaseTask "failed model requests require resume and use a fresh request identity"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let receipt =
                                        store.AdmitMessage(contentLimits, message directory "first" "Start work.")
                                        |> ok

                                    let seen = ResizeArray<TurnRequest>()

                                    let model =
                                        { emptyModel with
                                            turn =
                                                fun _ request _ ->
                                                    seen.Add request

                                                    if seen.Count = 1 then
                                                        Task.FromResult(
                                                            CallOutcome.Refused(
                                                                Problem.create (body "Provider unavailable.")
                                                            )
                                                        )
                                                    else
                                                        Task.FromResult(CallOutcome.Returned(response [])) }

                                    let execution = Execution(store, settings [] model)
                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    Expect.equal seen.Count 1 "a refusal does not replay the request"

                                    Expect.isTrue
                                        (store.Controls receipt.session |> ok).paused
                                        "failure suspends execution"

                                    let guidance =
                                        store.AdmitMessage(
                                            contentLimits,
                                            message directory "second" "Use this new constraint."
                                        )
                                        |> ok

                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    Expect.equal seen.Count 1 "new guidance remains queued while paused"

                                    store.ApplyControl(
                                        contentLimits,
                                        receipt.session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                    Expect.equal seen.Count 2 "resume authorizes one new request"

                                    Expect.containsAll
                                        seen[1].inputs
                                        [ receipt.entry; guidance.entry ]
                                        "new request includes both retained messages"

                                    let observations = store.Observations() |> ok

                                    Expect.equal
                                        (observations |> List.map _.id |> Set.ofList |> Set.count)
                                        2
                                        "each request has a distinct operation"

                                    return
                                        Expect.isTrue
                                            (observations
                                             |> List.groupBy _.id
                                             |> List.forall (fun (_, records) -> records.Length = 1))
                                            "no generic retry observation was created"
                                })

                    }
                testCaseTask "startup preserves old pending guidance but accepts work in an idle Session"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    let! pending, idle =
                                        task {
                                            use original = Store.openDirectory directory |> ok

                                            let pending =
                                                original.AdmitMessage(
                                                    contentLimits,
                                                    message directory "pending" "Retained work."
                                                )
                                                |> ok

                                            let idle =
                                                original.AdmitMessage(
                                                    contentLimits,
                                                    { message directory "idle" "Complete now." with
                                                        selector = "idle" }
                                                )
                                                |> ok

                                            do!
                                                Execution(original, settings [] emptyModel)
                                                    .RunUntilIdle(idle.session, CancellationToken.None)

                                            return pending, idle
                                        }

                                    use store = Store.openDirectory directory |> ok
                                    let execution = Execution(store, settings [] emptyModel)
                                    execution.Recover()

                                    Expect.isTrue
                                        (store.Controls pending.session |> ok).paused
                                        "retained work requires resume"

                                    Expect.isFalse
                                        (store.Controls idle.session |> ok).paused
                                        "an idle Session remains usable"

                                    store.AdmitMessage(
                                        contentLimits,
                                        { message directory "new" "New work." with
                                            selector = "idle" }
                                    )
                                    |> ok
                                    |> ignore

                                    do! execution.RunUntilIdle(idle.session, CancellationToken.None)

                                    Expect.isEmpty
                                        (store.PendingInputs idle.session |> ok)
                                        "new authorized work completes"

                                    return
                                        Expect.isNonEmpty
                                            (store.PendingInputs pending.session |> ok)
                                            "old guidance is retained"
                                })

                    } ] ]
