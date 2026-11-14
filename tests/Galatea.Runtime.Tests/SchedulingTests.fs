module Galatea.Runtime.SchedulingTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture
open Galatea.TestSupport

let private contentLimits =
    { maxParts = 32
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private body value = Content.text contentLimits value |> ok
let private exact value = ExactText.tryCreate 4096L value |> ok

let private declaration =
    { name = "work"
      description = "Controlled test work"
      inputSchema = exact "{}"
      contractKey = "work-v1" }

let private binding directory =
    Galatea.RuntimeFixture.binding directory [ "work" ]

let private message directory id text =
    { requestId = id
      selector = "main"
      requestedWorkdir = None
      binding = binding directory
      content = body text }

let private admitIn (store: Store) directory selector id text =
    store.AdmitMessage(
        contentLimits,
        { message directory id text with
            selector = selector }
    )
    |> ok

let private admitMsg (store: Store) directory id text = admitIn store directory "main" id text

let private ctrlAt (store: Store) session id instant value =
    store.ApplyControl(contentLimits, session, id, owner, value, instant) |> ok

let private ctrl (store: Store) session id value =
    ctrlAt store session id (now ()) value |> ignore

let private response items = billedResponse 10L 5L items
let private toolCall id = toolCallArgs id "work" "{}"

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

let private gates () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let private step (execution: Execution) session =
    task {
        let! _ = execution.Step(session, CancellationToken.None)
        return ()
    }

let private pump (execution: Execution) session predicate =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 3.0)

        while not (predicate ()) do
            let! _ = execution.Step(session, deadline.Token)
            do! Task.Delay(5, deadline.Token)
    }

let private settings tools model =
    { execSettings tools model with
        contentLimits = contentLimits
        prefix = fun _ -> Ok(body "instructions")
        inlineResultBytes = 2048L }

let private emptyModel =
    modelTurn (fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response [])))

let private tool key execute = toolAdapter declaration key execute
let private execTool execute = tool allowExec execute

let private prepareSessionWithResources (store: Store) directory selector items resources =
    let receipt = admitIn store directory selector selector "work"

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
    let receipt = admitMsg store directory "goal-call" "work"

    ctrlAt store receipt.session "goal" (Instant 1L) (SessionControl.Goal(0L, Some(exact "Finish work")))
    |> ignore

    let inputs = store.PendingInputs receipt.session |> ok
    let baseReq = request store directory receipt

    let _, observation =
        store.BeginModelStep(
            { baseReq with
                facts =
                    { baseReq.facts with
                        inputs = inputs |> List.map _.id }
                conversation = Transcript.appendInputs [] inputs },
            Instant 1L
        )
        |> ok

    let _, calls, _ =
        store.CommitTurn(contentLimits, observation.id, response [ toolCall "work" ], allowExec, Instant 2L)
        |> ok

    receipt.session, calls.Head

let tests =
    testList
        "scheduling"
        [ testList
              "e2e"
              [ storeTest "model and tool steps keep distinct invocation identities" (fun store directory ->
                    task {
                        let seen = ResizeArray<OperationContext>()
                        let mutable models = 0
                        let receipt = admitMsg store directory "first" "work"

                        let model =
                            modelTurn (fun context _ _ ->
                                seen.Add context
                                models <- models + 1

                                if models = 3 then
                                    admitMsg store directory "second" "new task" |> ignore

                                let items =
                                    if models <= 2 then
                                        [ toolCall (string models) ]
                                    else
                                        [ ModelItem.Text(body "done") ]

                                Task.FromResult(CallOutcome.Returned(response items)))

                        let adapter =
                            execTool (fun context _ _ ->
                                seen.Add context

                                if models = 1 then
                                    admitMsg store directory "steering" "also check this" |> ignore

                                Task.FromResult(CallOutcome.Returned(Some(body "result"))))

                        let execution = Execution(store, settings [ adapter ] model)
                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                        Expect.equal seen.Count 6 "tool cycle and a queued new response"

                        Expect.equal
                            (seen |> Seq.map _.callId |> Seq.distinct |> Seq.length)
                            6
                            "invocations keep distinct identities"
                    })
                testCaseTask "cancellation and pause allow explicit resume after tools finish"
                <| fun () ->
                    task {
                        for control in [ SessionControl.Cancel; SessionControl.Pause ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        let seen = ResizeArray<OperationContext>()
                                        let started, release = gates (), gates ()
                                        let mutable models = 0

                                        let model =
                                            modelTurn (fun context _ _ ->
                                                seen.Add context
                                                models <- models + 1

                                                Task.FromResult(
                                                    CallOutcome.Returned(
                                                        response (if models = 1 then [ toolCall "work" ] else [])
                                                    )
                                                ))

                                        let adapter =
                                            execTool (fun _ _ _ ->
                                                task {
                                                    started.SetResult()
                                                    do! release.Task
                                                    return CallOutcome.Returned(Some(body "result"))
                                                })

                                        let receipt = admitMsg store directory "first" "work"
                                        let execution = Execution(store, settings [ adapter ] model)
                                        do! pump execution receipt.session (fun () -> started.Task.IsCompleted)
                                        ctrl store receipt.session "stop" control

                                        if control = SessionControl.Pause then
                                            do! step execution receipt.session

                                        ctrl store receipt.session "resume" SessionControl.Resume
                                        admitMsg store directory "continue" "continue" |> ignore
                                        release.SetResult()
                                        do! pump execution receipt.session (fun () -> seen.Count = 2)
                                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                        Expect.equal seen.Count 2 "one model step before and after resume"

                                        Expect.notEqual
                                            seen[0].callId
                                            seen[1].callId
                                            "resume starts a distinct invocation"
                                    })
                    }
                storeTest "output repair suspends on model failure until explicit resume" (fun store directory ->
                    task {
                        let seen = ResizeArray<OperationContext>()

                        let model =
                            modelTurn (fun context _ _ ->
                                seen.Add context

                                let outcome =
                                    match seen.Count with
                                    | 1 ->
                                        CallOutcome.Returned
                                            { response [] with
                                                stopReason = StopReason.OutputLimit }
                                    | 2 -> CallOutcome.Failed(Problem.create (body "provider failure"))
                                    | _ -> CallOutcome.Returned(response [])

                                Task.FromResult outcome)

                        let receipt = admitMsg store directory "first" "work"
                        let execution = Execution(store, settings [] model)
                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                        Expect.equal seen.Count 2 "failure suspends the repair loop"
                        Expect.notEqual seen[0].callId seen[1].callId "repair starts a distinct invocation"

                        ctrl store receipt.session "resume" SessionControl.Resume
                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                        Expect.equal seen.Count 3 "explicit resume starts a new request"
                        Expect.notEqual seen[2].callId seen[1].callId "resume starts a distinct invocation"
                    })
                storeTest
                    "storage failure inside a tool stops dispatch without recording a refusal"
                    (fun store directory ->
                        task {
                            let _, calls = prepare store directory [ toolCall "failure" ] None

                            let adapter =
                                execTool (fun _ _ _ ->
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

                            Expect.all
                                observations
                                (fun observation -> observation.outcome.IsNone)
                                "no false tool outcome commits"
                        })
                storeTest "Session status remains coherent while model work commits" (fun store directory ->
                    task {
                        let first = admitMsg store directory "initial" "work"
                        use start = new ManualResetEventSlim(false)

                        let writer =
                            Task.Run(fun () ->
                                start.Wait()

                                for index in 1..300 do
                                    let receipt =
                                        if index = 1 then
                                            first
                                        else
                                            admitMsg store directory (string index) "work"

                                    let _, observation =
                                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                                    Thread.Yield() |> ignore

                                    store.CommitTurn(contentLimits, observation.id, response [], noTools, now ())
                                    |> ok
                                    |> ignore)

                        let mutable mixed = false
                        let mutable samples = 0
                        start.Set()

                        while not writer.IsCompleted do
                            let status = store.SessionStatus first.session |> ok |> Option.get

                            mixed <- mixed || ((status.state = SessionState.Running) <> (status.runningCalls = 1))

                            samples <- samples + 1
                            do! Task.Delay 1

                        do! writer
                        Expect.isGreaterThan samples 0 "reader overlaps the writer"
                        Expect.isFalse mixed "a status contains facts from one committed state"
                    })
                storeTest
                    "storage failure during claim stops provider IO and shutdown suspends the Session"
                    (fun store directory ->
                        task {
                            let receipt = admitMsg store directory "work" "work"

                            store.Transact(fun transaction ->
                                StoreRecords.execute
                                    transaction
                                    "CREATE TEMP TRIGGER refuse_claim BEFORE INSERT ON observations BEGIN SELECT RAISE(ABORT, 'injected claim failure'); END;"
                                    []
                                |> ignore)
                            |> ok

                            let mutable calls = 0

                            let model =
                                modelTurn (fun _ _ _ ->
                                    calls <- calls + 1
                                    Task.FromResult(CallOutcome.Returned(response [])))

                            let execution = Execution(store, settings [] model)
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                            do!
                                throwsTask<StoreFailure>
                                    (fun () -> task { return! execution.Run(stop.Token) })
                                    "claim storage failure exits the scheduler"

                            Expect.equal calls 0 "no adapter ran"

                            Expect.isTrue
                                (store.Controls receipt.session |> ok).paused
                                "host shutdown suspends pending work without relabelling the storage failure"

                            Expect.isEmpty (store.ActiveCalls() |> ok) "failed claim rolled back"
                        })
                storeTest
                    "cancellation stops a running tool without proving physical termination"
                    (fun store directory ->
                        task {
                            let session, call = prepareGoalCall store directory
                            let started, cancelled = gates (), gates ()

                            let physical =
                                TaskCompletionSource<CallOutcome<AgentContent option>>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let mutable current = 10L

                            let adapter =
                                execTool (fun _ _ token ->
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
                                do! step execution session
                                do! started.Task.WaitAsync(TimeSpan.FromSeconds 3.0)
                                ctrlAt store session "cancel" (Instant 20L) SessionControl.Cancel |> ignore
                                Interlocked.Exchange(&current, 20L) |> ignore
                                do! step execution session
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
                                | Some(CallOutcome.Indeterminate _) -> ()
                                | outcome -> failtestf "Expected an unknown external outcome, got %A" outcome
                            finally
                                physical.TrySetResult(CallOutcome.Returned None) |> ignore
                        })
                storeTest "unchanged running work does not rebuild Session snapshots" (fun store directory ->
                    task {
                        let session, _ = prepare store directory [ toolCall "pending" ] None
                        let entered, release = gates (), gates ()

                        let adapter =
                            execTool (fun _ _ _ ->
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

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! step execution session
                                        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                                        Expect.sequenceEqual
                                            updates
                                            [ session ]
                                            "start and visit publish one committed snapshot"

                                        updates.Clear()

                                        for _ in 1..4 do
                                            do! step execution session

                                        Expect.isEmpty updates "visiting unchanged work requires no snapshot"
                                        ctrl store session "pause" SessionControl.Pause
                                        do! step execution session

                                        Expect.sequenceEqual
                                            updates
                                            [ session ]
                                            "changed controls still publish during a running call"

                                        updates.Clear()
                                        do! step execution session
                                        Expect.isEmpty updates "a stable pause is not published again"
                                    })
                                (fun () ->
                                    task {
                                        release.TrySetResult() |> ignore
                                        return! execution.Drain()
                                    })
                    })
                storeCase
                    "scheduler candidates omit idle history and retain new and cancelled running work"
                    (fun store directory ->
                        for index in 1..8 do
                            prepareSession store directory (string index) [] None |> ignore

                        Expect.isEmpty (store.SchedulingSessions() |> ok) "idle open Sessions need no dispatch scan"
                        let receipt = admitIn store directory "1" "new" "new work"

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ receipt.session ]
                            "new input is visible immediately"

                        let _, observation =
                            store.BeginModelStep(request store directory receipt, now ()) |> ok

                        ctrl store receipt.session "close" SessionControl.Close

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ receipt.session ]
                            "an ended Session remains eligible for cancellation of its running model"

                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.equal
                            (store.Conversation(receipt.session, contentLimits) |> ok)
                            ([], [])
                            "closed context is released before the late response"

                        store.CommitTurn(contentLimits, observation.id, response [], noTools, now ())
                        |> ok
                        |> ignore

                        Expect.isEmpty
                            (store.SchedulingSessions() |> ok)
                            "settled cancelled work needs no further scan")
                storeTest
                    "idle host waits for a committed message without periodic Session notifications"
                    (fun store directory ->
                        task {
                            admitMsg store directory "first" "hello" |> ignore
                            let idle, second = gates (), gates ()
                            let mutable notifications = 0
                            let mutable turns = 0

                            let model =
                                modelTurn (fun _ _ _ ->
                                    if Interlocked.Increment(&turns) = 2 then
                                        second.TrySetResult() |> ignore

                                    Task.FromResult(CallOutcome.Returned(response [])))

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
                            let await (work: Task) = work.WaitAsync(TimeSpan.FromSeconds 3.)

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! await idle.Task
                                            do! Task.Delay 100
                                            let before = Volatile.Read(&notifications)
                                            do! Task.Delay 100

                                            Expect.equal
                                                (Volatile.Read(&notifications))
                                                before
                                                "idle waiting emits no polling updates"

                                            admitMsg store directory "second" "new guidance" |> ignore
                                            do! await second.Task
                                            Expect.equal turns 2 "a committed message wakes the same host"
                                        })
                                    (fun () ->
                                        task {
                                            cancellation.Cancel()
                                            return! await running
                                        })
                        })
                storeCase "scheduler candidates retain natural goal stops without pending input" (fun store directory ->
                    let receipt = admitMsg store directory "goal" "work"
                    ctrl store receipt.session "set-goal" (SessionControl.Goal(0L, Some(exact "Finish work")))
                    let inputs = store.PendingInputs receipt.session |> ok
                    let baseReq = request store directory receipt

                    let _, observation =
                        store.BeginModelStep(
                            { baseReq with
                                facts =
                                    { baseReq.facts with
                                        inputs = inputs |> List.map _.id }
                                conversation = Transcript.appendInputs [] inputs },
                            now ()
                        )
                        |> ok

                    store.CommitTurn(contentLimits, observation.id, response [], noTools, now ())
                    |> ok
                    |> ignore

                    Expect.isFalse (store.HasUsefulInput receipt.session |> ok) "the model consumed all guidance"
                    Expect.isEmpty (store.ActiveCalls() |> ok) "the model stopped"

                    Expect.equal
                        (store.SchedulingSessions() |> ok)
                        [ receipt.session ]
                        "the goal still needs continuation"

                    Expect.isSome
                        (store.PrepareContinuation(receipt.session, contentLimits) |> ok)
                        "the candidate produces its bounded continuation")
                storeCase "host liveness includes saved tool outcomes but excludes paused work" (fun store directory ->
                    let session, calls = prepare store directory [ toolCall "queued" ] None

                    let execution =
                        Execution(
                            store,
                            settings [ execTool (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)) ] emptyModel
                        )

                    Expect.isTrue execution.HasPendingWork "admitted tool can run without another client"
                    Expect.equal (store.ToolReadiness calls.Head |> ok) ToolReadiness.Ready "queued work is ready"
                    Expect.isTrue execution.IsBusy "ready work keeps EOF waiting"
                    let _, observation = store.StartTool(calls.Head.id, now ()) |> ok

                    Expect.equal
                        (store.ToolReadiness calls.Head |> ok)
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
                        (store.ToolReadiness calls.Head |> ok)
                        ToolReadiness.Settled
                        "the refusal is a saved tool outcome"

                    Expect.isEmpty (store.ReadyTools session |> ok) "dispatch uses the same readiness"
                    Expect.isError (store.StartTool(calls.Head.id, now ())) "the original tool cannot be replayed"

                    Expect.equal
                        (store.SchedulingSessions() |> ok)
                        [ session ]
                        "the result keeps its Session in the candidate set"

                    ctrl store session "pause" SessionControl.Pause
                    Expect.isFalse execution.HasPendingWork "paused result processing cannot advance"

                    Expect.equal
                        (store.ToolReadiness calls.Head |> ok)
                        ToolReadiness.Settled
                        "pause does not change the saved outcome"

                    Expect.equal
                        (store.SchedulingSessions() |> ok)
                        [ session ]
                        "dispatch retains authority over paused candidates")
                storeCase "a model step starts directly and cannot enter the tool queue" (fun store directory ->
                    let receipt = admitMsg store directory "direct" "work"
                    let prepared = request store directory receipt
                    let call, observation = store.BeginModelStep(prepared, now ()) |> ok

                    Expect.equal
                        (store.CallState call.id |> ok)
                        CallState.Running
                        "the committed model step is already running"

                    Expect.isTrue (store.ModelInFlight receipt.session |> ok) "one model slot belongs to this Session"
                    Expect.isEmpty (store.ReadyTools receipt.session |> ok) "model requests are never queued as tools"
                    Expect.isError (store.StartTool(call.id, now ())) "tool dispatch refuses a model request"
                    Expect.isError (store.BeginModelStep(prepared, now ())) "the Session cannot start a second request"

                    Expect.equal
                        (store.Observations() |> ok)
                        [ observation ]
                        "rejected starts create no observation records")
                storeTest "claimed tools stay busy before worker registration" (fun store directory ->
                    task {
                        let session, calls = prepare store directory [ toolCall "queued" ] None
                        let mutable current: Execution option = None
                        let observed = ResizeArray<CallState * bool * bool>()

                        let configuration =
                            { settings
                                  [ execTool (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)) ]
                                  emptyModel with
                                notify =
                                    function
                                    | RuntimeEvent.CallChanged(call, _, CallState.Running) when call.id = calls.Head.id ->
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
                        Expect.isFalse execution.HasPendingWork "no future work remains"
                    })
                storeTest
                    "a running scheduler rejects another driver and permits live state queries"
                    (fun store directory ->
                        task {
                            let receipt = admitMsg store directory "first" "work"
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                            let execution = Execution(store, settings [] emptyModel)
                            let host = execution.Run(stop.Token)

                            let rejected (drive: unit -> Task) =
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
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! rejected (fun () -> step execution receipt.session)

                                            do!
                                                rejected (fun () ->
                                                    execution.RunUntilIdle(receipt.session, CancellationToken.None))

                                            do! rejected (fun () -> execution.Drain())
                                            do! rejected (fun () -> task { execution.Recover() })
                                            execution.IsBusy |> ignore
                                            execution.HasPendingWork |> ignore
                                            execution.EstimateContext receipt.session |> ignore
                                        })
                                    (fun () ->
                                        task {
                                            stop.Cancel()

                                            try
                                                return! host
                                            with :? OperationCanceledException ->
                                                return ()
                                        })

                            do!
                                throwsTask<exn>
                                    (fun () -> execution.RunUntilIdle(receipt.session, CancellationToken.None))
                                    "a stopped host cannot resume its own execution object"
                        })
                storeTest
                    "run cancellation commits a returned model result before releasing ownership"
                    (fun store directory ->
                        task {
                            admitMsg store directory "first" "work" |> ignore
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                            let mutable calls = 0

                            let model =
                                modelTurn (fun _ _ _ ->
                                    Interlocked.Increment(&calls) |> ignore
                                    let returned = Task.FromResult(CallOutcome.Returned(response []))
                                    stop.Cancel()
                                    returned)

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

                            Expect.equal calls 1 "cleanup does not repeat provider IO"
                        })
                testCaseTask "run retains a scheduler failure while committing already returned work"
                <| fun () ->
                    task {
                        for failure in
                            [ InvalidOperationException("scheduler failed") :> exn
                              OperationCanceledException("foreign cancellation", CancellationToken(true)) :> exn ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        admitMsg store directory "first" "work" |> ignore
                                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                                        let mutable failClock = 0
                                        let mutable calls = 0

                                        let model =
                                            modelTurn (fun _ _ _ ->
                                                Interlocked.Increment(&calls) |> ignore
                                                Volatile.Write(&failClock, 1)
                                                Task.FromResult(CallOutcome.Returned(response [])))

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

                                        Expect.equal calls 1 "cleanup does not repeat provider IO"
                                    })
                    }
                storeTest
                    "run joins work and preserves scheduler and cancellation callback failures"
                    (fun store directory ->
                        task {
                            admitMsg store directory "first" "work" |> ignore
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                            let pending =
                                TaskCompletionSource<CallOutcome<TurnResponse>>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let entered = gates ()
                            let mutable failClock = 0
                            let primary = InvalidOperationException("scheduler failed")

                            let model =
                                modelTurn (fun _ _ cancellation ->
                                    cancellation.Register(fun () -> invalidOp "cancellation callback failed")
                                    |> ignore

                                    Volatile.Write(&failClock, 1)
                                    entered.TrySetResult() |> ignore
                                    pending.Task)

                            let configuration =
                                { settings [] model with
                                    clock =
                                        fun () ->
                                            if Interlocked.Exchange(&failClock, 0) = 1 then
                                                raise primary

                                            now () }

                            let execution =
                                Execution(store, configuration, shutdownTimeout = TimeSpan.FromMilliseconds 200.)

                            let mutable observed: AggregateException option = None

                            try
                                let host = execution.Run(stop.Token)
                                do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                execution.Wake()
                                do! host.WaitAsync(TimeSpan.FromSeconds 5.0)
                            with :? AggregateException as error ->
                                observed <- Some error

                            let errors = observed.Value.Flatten().InnerExceptions
                            Expect.isTrue (obj.ReferenceEquals(errors[0], primary)) "scheduler failure remains first"

                            Expect.isTrue
                                (errors
                                 |> Seq.exists (fun error -> error.Message = "cancellation callback failed"))
                                "cleanup preserves the callback failure"

                            let observations = store.Observations() |> ok

                            Expect.isSome
                                observations.Head.completedAt
                                "callback failure does not skip result collection"

                            pending.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                        })
                storeTest "run recovery rejection leaves prior active work untouched" (fun store directory ->
                    task {
                        let receipt = admitMsg store directory "first" "work"
                        let entered = gates ()

                        let pending =
                            TaskCompletionSource<CallOutcome<TurnResponse>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let mutable cancelled = 0

                        let model =
                            modelTurn (fun _ _ cancellation ->
                                cancellation.Register(fun () -> Interlocked.Increment(&cancelled) |> ignore)
                                |> ignore

                                entered.TrySetResult() |> ignore
                                pending.Task)

                        let execution = Execution(store, settings [] model)

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! pump execution receipt.session (fun () -> entered.Task.IsCompleted)
                                        let original = store.Observations() |> ok
                                        let mutable rejected = false

                                        try
                                            do! execution.Run(CancellationToken.None)
                                        with :? InvalidOperationException as error ->
                                            rejected <- error.Message.Contains "Recovery requires"

                                        Expect.isTrue rejected "Run rejects recovery over existing in-memory work"

                                        Expect.equal
                                            (store.Observations() |> ok)
                                            original
                                            "rejected recovery does not alter the CallObservation"

                                        Expect.equal
                                            (Volatile.Read(&cancelled))
                                            0
                                            "rejected startup does not invoke cleanup"
                                    })
                                (fun () ->
                                    task {
                                        pending.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                                        return! execution.Drain()
                                    })
                    })
                storeTest
                    "run cancellation waits for source preparation without a separate drain"
                    (fun store directory ->
                        task {
                            admitMsg store directory "first" "work" |> ignore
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
                                            Ok(body "instructions") }

                            let execution = Execution(store, configuration)
                            let host = execution.Run(stop.Token)

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! signaled =
                                                TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 3.0)

                                            Expect.isTrue signaled "source callback entered"
                                            stop.Cancel()
                                            Expect.isFalse host.IsCompleted "Run owns cleanup until source IO stops"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            stop.Cancel()
                                            return! host.WaitAsync(TimeSpan.FromSeconds 5.0)
                                        })

                            Expect.equal (Volatile.Read(&finished)) 1 "source IO finished before Run returned"
                        })
                storeTest
                    "run recovers abandoned observations even when scheduling is already cancelled"
                    (fun store directory ->
                        task {
                            let receipt = admitMsg store directory "first" "work"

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

                            Expect.notEqual recovered.outcome None "recovery records the unknown external outcome"
                        })
                storeTest "commit notifications can read state but cannot reenter the scheduler" (fun store directory ->
                    task {
                        let receipt = admitMsg store directory "first" "work"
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

                                            rejections.Add(execution.Step(receipt.session, CancellationToken.None))
                                        | _ -> () }

                        let execution = Execution(store, configuration)
                        current <- Some execution
                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                        Expect.isTrue sawCommitted "the notification observes an already committed CallObservation"
                        Expect.equal rejections.Count 1 "a notification cannot become another scheduling owner"

                        for rejected in rejections do
                            do!
                                throwsTask<InvalidOperationException>
                                    (fun () ->
                                        task {
                                            let! _ = rejected
                                            return ()
                                        })
                                    "the guard rejects the driver invoked synchronously by the notification"

                        Expect.isFalse execution.IsBusy "the completion scan finishes before idle is reported"
                    })
                storeTest "slow request files do not block another Session in the host loop" (fun store directory ->
                    task {
                        let slow = admitMsg store directory "slow" "work"
                        use entered = new ManualResetEventSlim(false)
                        use release = new ManualResetEventSlim(false)
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                        let fastEntered = gates ()

                        let model =
                            modelTurn (fun context _ _ ->
                                if context.session <> slow.session then
                                    fastEntered.TrySetResult() |> ignore

                                Task.FromResult(CallOutcome.Returned(response [])))

                        let configuration =
                            { settings [] model with
                                prefix =
                                    fun session ->
                                        if session.id = slow.session then
                                            entered.Set()
                                            release.Wait()

                                        Ok(body "instructions")
                                limits =
                                    { ExecutionLimits.defaults with
                                        maxRunningCalls = 1
                                        maxProviderTurns = 1 } }

                        let execution = Execution(store, configuration)
                        let host = Task.Run(fun () -> execution.Run(stop.Token) :> Task)

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! slowStarted =
                                            TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 5.0)

                                        Expect.isTrue slowStarted "slow file preparation entered"
                                        admitIn store directory "fast" "fast" "work" |> ignore
                                        execution.Wake()

                                        let! fastDispatched =
                                            TestWait.ForTask(fastEntered.Task, TimeSpan.FromSeconds 5.0)

                                        Expect.isTrue
                                            fastDispatched
                                            "the host dispatches another Session before the slow files finish"

                                        Expect.isFalse release.IsSet "the slow preparation remains blocked"

                                        Expect.isTrue
                                            execution.HasPendingWork
                                            "physical file preparation keeps the host alive"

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
                                    })
                    })
                storeTest
                    "a failed preparation from an old binding cannot pause its replacement"
                    (fun store directory ->
                        task {
                            let receipt = admitMsg store directory "first" "work"
                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                            let dispatched = ConcurrentQueue<string>()

                            let model =
                                modelTurn (fun _ request _ ->
                                    dispatched.Enqueue request.binding.model
                                    Task.FromResult(CallOutcome.Returned(response [])))

                            let configuration =
                                { settings [] model with
                                    prefix =
                                        fun session ->
                                            if session.binding.model = "test" then
                                                entered.Set()
                                                release.Wait()
                                                raise (IOException "The old instruction directory is unreadable.")

                                            Ok(body "new instructions") }

                            let execution = Execution(store, configuration)
                            let driving = execution.RunUntilIdle(receipt.session, stop.Token)

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! oldStarted =
                                                TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 5.0)

                                            Expect.isTrue oldStarted "old preparation entered"

                                            ctrl
                                                store
                                                receipt.session
                                                "bind"
                                                (SessionControl.Bind
                                                    { BindingChange.empty with
                                                        model = Some "replacement" })

                                            release.Set()
                                            let! finished = TestWait.ForTask(driving, TimeSpan.FromSeconds 5.0)
                                            Expect.isTrue finished "the replacement runs to idle"
                                            do! driving

                                            Expect.equal
                                                (List.ofSeq dispatched)
                                                [ "replacement" ]
                                                "only current sources reach a provider"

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
                                        })
                        })
                testCaseTask "cancel pause and close discard completed preparations without keeping the host alive"
                <| fun () ->
                    task {
                        for control in [ SessionControl.Cancel; SessionControl.Pause; SessionControl.Close ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        let receipt = admitMsg store directory "first" "work"
                                        use entered = new ManualResetEventSlim(false)
                                        use release = new ManualResetEventSlim(false)
                                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                                        let configuration =
                                            { settings [] emptyModel with
                                                prefix =
                                                    fun _ ->
                                                        entered.Set()
                                                        release.Wait()
                                                        Ok(body "instructions") }

                                        let execution = Execution(store, configuration)

                                        do!
                                            withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! step execution receipt.session

                                                        let! signaled =
                                                            TestWait.ForSignal(
                                                                entered.WaitHandle,
                                                                TimeSpan.FromSeconds 5.0
                                                            )

                                                        Expect.isTrue signaled "preparation entered"
                                                        ctrl store receipt.session "stop" control
                                                        release.Set()
                                                        do! execution.RunUntilIdle(receipt.session, stop.Token)

                                                        Expect.isEmpty
                                                            (store.Observations() |> ok)
                                                            "stopped preparation cannot claim provider IO"

                                                        Expect.isFalse
                                                            execution.HasPendingWork
                                                            "completed unused preparation is removed"
                                                    })
                                                (fun () ->
                                                    task {
                                                        release.Set()
                                                        return! execution.Drain()
                                                    })
                                    })
                    }
                storeTest
                    "context estimates reuse prepared values and immediately reject changed authority"
                    (fun store directory ->
                        task {
                            let receipt = admitMsg store directory "first" "work"
                            let mutable reads = 0

                            let configuration =
                                { settings [] emptyModel with
                                    prefix =
                                        fun _ ->
                                            Interlocked.Increment(&reads) |> ignore
                                            Ok(body "instructions") }

                            let execution = Execution(store, configuration)

                            Expect.isNone
                                (execution.EstimateContext receipt.session)
                                "queries do not prepare a first request"

                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                            let estimate = execution.EstimateContext receipt.session
                            Expect.isSome estimate "an idle Session retains its latest prepared request estimate"

                            Expect.equal
                                (execution.EstimateContext receipt.session)
                                estimate
                                "repeated queries use the cache"

                            Expect.equal reads 1 "estimate queries never reread files"

                            ctrl
                                store
                                receipt.session
                                "bind"
                                (SessionControl.Bind
                                    { BindingChange.empty with
                                        model = Some "replacement" })

                            Expect.isNone
                                (execution.EstimateContext receipt.session)
                                "binding changes invalidate immediately"

                            Expect.equal reads 1 "invalidating an estimate does not prepare another request"

                            admitMsg store directory "later" "new work" |> ignore
                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)

                            Expect.isSome
                                (execution.EstimateContext receipt.session)
                                "the next request refreshes the cache"

                            Expect.equal reads 2 "a new turn rereads the prefix"

                            ctrl store receipt.session "cancel" SessionControl.Cancel

                            Expect.isNone
                                (execution.EstimateContext receipt.session)
                                "a cancel boundary invalidates immediately"
                        })
                testCaseTask "prefix refusals and exceptions cannot imitate typed dispatch decisions"
                <| fun () ->
                    task {
                        for detail, failPrefix in
                            [ for detail in
                                  [ "Request context changed before dispatch."
                                    "Token budget cannot cover the next CallObservation." ] do
                                  for failPrefix in
                                      [ (fun detail -> Error detail)
                                        (fun detail -> raise (IOException detail))
                                        (fun detail -> invalidOp detail) ] do
                                      detail, failPrefix ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        let receipt = admitMsg store directory "first" "work"

                                        let execution =
                                            Execution(
                                                store,
                                                { settings [] emptyModel with
                                                    prefix = fun _ -> failPrefix detail }
                                            )

                                        do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                                        let controls = store.Controls receipt.session |> ok
                                        Expect.isTrue controls.paused "a composition failure pauses the context"

                                        Expect.isFalse
                                            controls.budgetPaused
                                            "only an actual budget precondition pauses the budget"

                                        Expect.isEmpty (store.Observations() |> ok) "no provider IO is claimed"
                                    })
                    }
                storeTest
                    "one host round scans child reports once and standalone steps continue the scan"
                    (fun store directory ->
                        task {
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

                            let delegateBinding =
                                { binding directory with
                                    tools = set [ "delegate" ] }

                            let parent =
                                store.AdmitMessage(
                                    contentLimits,
                                    { message directory "parent" "divide work" with
                                        binding = delegateBinding }
                                )
                                |> ok

                            let parentReq = request store directory parent

                            let _, turn =
                                store.BeginModelStep(
                                    { parentReq with
                                        facts =
                                            { parentReq.facts with
                                                binding = delegateBinding
                                                tools = [ delegateDeclaration ] } },
                                    now ()
                                )
                                |> ok

                            let items = [ for index in 1..129 -> toolCallArgs (string index) "delegate" "{}" ]

                            let _, calls, _ =
                                store.CommitTurn(
                                    { contentLimits with maxParts = 256 },
                                    turn.id,
                                    response items,
                                    allowExec,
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
                                            { definition = exact "Produce a useful result."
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
                                    { parentReq with
                                        facts =
                                            { parentReq.facts with
                                                session = last
                                                binding = delegateBinding
                                                tools = []
                                                inputs = inputs |> List.map _.id }
                                        conversation = Transcript.appendInputs [] inputs },
                                    now ()
                                )
                                |> ok

                            store.CommitTurn(contentLimits, finished.id, response [], noTools, now ())
                            |> ok
                            |> ignore

                            for session in store.Sessions() |> ok do
                                ctrl store session.id ("pause:" + SessionId.toText session.id) SessionControl.Pause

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

                            let reports () =
                                store.PendingInputs parent.session
                                |> ok
                                |> List.filter (fun input -> input.kind = InputKind.Observation)

                            let configuration =
                                { settings [] emptyModel with
                                    limits = configuredLimits
                                    notify =
                                        function
                                        | RuntimeEvent.SessionChanged session when not stop.IsCancellationRequested ->
                                            visited <- visited + 1
                                            visitedSessions <- Set.add session visitedSessions

                                            if visited = candidates.Length then
                                                pendingBeforeCleanup <- current.Value.HasPendingWork
                                                reportsBeforeCleanup <- (reports ()).Length
                                                stop.Cancel()
                                        | _ -> () }

                            let execution = Execution(store, configuration)
                            current <- Some execution

                            try
                                do! execution.Run(stop.Token)
                            with :? OperationCanceledException ->
                                ()

                            Expect.equal visited candidates.Length "the test stops after one complete host round"
                            Expect.equal visitedSessions (Set.ofList candidates) "the round visits each candidate once"

                            Expect.equal
                                reportsBeforeCleanup
                                0
                                "one round inspects the first 128 waiting children only"

                            Expect.equal (reports ()).Length 1 "Run cleanup advances the next bounded report batch"

                            Expect.isTrue
                                pendingBeforeCleanup
                                "the ready report beyond that batch keeps the host alive until cleanup"

                            let resumed = Execution(store, configuration)
                            do! step resumed parent.session

                            Expect.equal
                                (reports ()).Length
                                1
                                "a standalone step does not duplicate the drained report"

                            do! resumed.RunUntilIdle(parent.session, CancellationToken.None)
                            Expect.equal (reports ()).Length 1 "standalone idle driving does not duplicate a report"
                        })
                testCaseTask "complete reasoning takes precedence over streamed reasoning"
                <| fun () ->
                    task {
                        for complete in [ None; Some "complete summary" ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        let receipt = admitMsg store directory "first" "work"

                                        let model =
                                            modelTurn (fun context _ _ ->
                                                context.stream
                                                    { session = context.session
                                                      turn = context.callId
                                                      reasoning = true
                                                      text = "partial summary" }

                                                Task.FromResult(
                                                    CallOutcome.Returned
                                                        { response [] with
                                                            visibleReasoning = complete }
                                                ))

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

                                        // Dispatch prepares the Call again; its resources must not replace the stored classification.
                                        let adapter =
                                            execTool (fun _ _ token ->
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

                                        do!
                                            withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            pump execution first (fun () ->
                                                                Volatile.Read(&entered) = 1)

                                                        do!
                                                            pump execution second (fun () ->
                                                                Volatile.Read(&entered) = 2)

                                                        do! step execution queued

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

                                                        Expect.equal
                                                            entered
                                                            3
                                                            "ordinary work proceeds after its slot is released"
                                                    })
                                                (fun () ->
                                                    task {
                                                        release.TrySetResult() |> ignore
                                                        return! execution.Drain()
                                                    })
                                    })
                    }
                testCaseTask "independent work overlaps while work sharing an exclusion key waits"
                <| fun () ->
                    task {
                        for key in [ None; Some "resource" ] do
                            do!
                                withStore (fun store directory ->
                                    task {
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
                                        do! pump execution session (fun () -> Volatile.Read(&entered) >= expected)

                                        for _ in 1..3 do
                                            do! step execution session

                                        Expect.equal
                                            entered
                                            expected
                                            "the second shared-key action cannot enter before the first returns"

                                        release.SetResult()
                                        do! execution.RunUntilIdle(session, CancellationToken.None)
                                        Expect.equal entered 2 "both actions eventually execute"
                                    })
                    }
                storeTest
                    "timed-out physical work and newly dispatched work share one capacity limit"
                    (fun store directory ->
                        task {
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
                                execTool (fun context _ _ ->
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

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                pump execution oldSession (fun () ->
                                                    oldCalls
                                                    |> List.forall (fun call ->
                                                        store.CallState call.id |> ok = CallState.Blocked))

                                            do! execution.Drain()
                                            do! step execution newSession

                                            let dispatched =
                                                newCalls
                                                |> List.filter (fun call ->
                                                    store.CallState call.id |> ok = CallState.Running)

                                            Expect.equal
                                                dispatched.Length
                                                1
                                                "three unfinished old tasks leave one slot even before the new adapter returns its Task"

                                            dispatch.Set()
                                            do! pump execution newSession (fun () -> Volatile.Read(&newEntered) = 1)
                                            oldPhysical.SetResult(CallOutcome.Returned None)
                                            newPhysical.SetResult(CallOutcome.Returned None)
                                            do! execution.RunUntilIdle(newSession, CancellationToken.None)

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
                                        })
                        })
                testCaseTask "a late physical failure is reported and a late ledger failure stops scheduling"
                <| fun () ->
                    task {
                        for ledger in [ false; true ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        let session, calls = prepare store directory [ toolCall "a" ] None

                                        let physical =
                                            TaskCompletionSource<CallOutcome<AgentContent option>>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            )

                                        let problems = ConcurrentQueue<string>()

                                        let configuration =
                                            { settings [ execTool (fun _ _ _ -> physical.Task) ] emptyModel with
                                                operationTimeout = TimeSpan.FromMilliseconds 50.0
                                                notify =
                                                    function
                                                    | RuntimeEvent.Problem(_, text) -> problems.Enqueue text
                                                    | _ -> () }

                                        let execution = Execution(store, configuration)

                                        do!
                                            pump execution session (fun () ->
                                                store.CallState calls.Head.id |> ok = CallState.Blocked)

                                        physical.SetException(
                                            if ledger then
                                                StoreFailure(IOException "ledger lost") :> exn
                                            else
                                                IOException "disk vanished"
                                        )

                                        if ledger then
                                            do!
                                                throwsTask<exn>
                                                    (fun () -> step execution session)
                                                    "a late ledger failure remains fatal"
                                        else
                                            do! step execution session

                                            Expect.isTrue
                                                (problems |> Seq.exists (fun text -> text.Contains "disk vanished"))
                                                "the late failure reaches the Session as evidence"

                                        return! execution.Drain()
                                    })
                    }
                storeTest "provider capacity includes timed-out physical turns across Sessions" (fun store directory ->
                    task {
                        let first = admitMsg store directory "first" "work"
                        let second = admitIn store directory "second" "second" "work"

                        let physical =
                            TaskCompletionSource<CallOutcome<TurnResponse>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let mutable entered = 0

                        let model =
                            modelTurn (fun context _ _ ->
                                Interlocked.Increment(&entered) |> ignore

                                if context.session = first.session then
                                    physical.Task
                                else
                                    Task.FromResult(CallOutcome.Returned(response [])))

                        let configuration =
                            { settings [] model with
                                operationTimeout = TimeSpan.FromMilliseconds 50.0
                                limits =
                                    { ExecutionLimits.defaults with
                                        maxRunningCalls = 4
                                        maxProviderTurns = 1 } }

                        let execution = Execution(store, configuration)

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do!
                                            pump execution first.session (fun () ->
                                                store.Calls()
                                                |> ok
                                                |> List.exists (fun (call, state) ->
                                                    call.session = first.session
                                                    && call.target = CallTarget.Model
                                                    && state = CallState.Settled))

                                        do! execution.Drain()
                                        do! step execution second.session

                                        Expect.isEmpty
                                            (store.Calls()
                                             |> ok
                                             |> List.filter (fun (call, _) -> call.session = second.session))
                                            "a completed timeout does not free provider IO capacity"

                                        Expect.equal
                                            (Volatile.Read(&entered))
                                            1
                                            "the second provider has not been called"

                                        physical.SetResult(CallOutcome.Returned(response []))
                                        do! pump execution second.session (fun () -> Volatile.Read(&entered) = 2)
                                        return! execution.RunUntilIdle(second.session, CancellationToken.None)
                                    })
                                (fun () ->
                                    task {
                                        physical.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                                        return! execution.Drain()
                                    })
                    })
                testCaseTask "model budget settles merged streamed and final usage"
                <| fun () ->
                    task {
                        for input in [ 20L; 20_000L ] do
                            do!
                                withStore (fun store directory ->
                                    task {
                                        let receipt = admitMsg store directory "first" "work"

                                        let model =
                                            modelTurn (fun context _ _ ->
                                                context.observeUsage
                                                    { ModelUsage.unknown with
                                                        inputTokens = Some input }

                                                Task.FromResult(
                                                    CallOutcome.Returned
                                                        { response [] with
                                                            usage =
                                                                { ModelUsage.unknown with
                                                                    outputTokens = Some 5L } }
                                                ))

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

                                        Expect.equal
                                            (store.BudgetUsage receipt.session |> ok)
                                            (input + 5L)
                                            "the merged usage replaces the reservation whether below or above the estimate"
                                    })
                    }
                storeTest
                    "new guidance waits for all initial tool results while siblings run in parallel"
                    (fun store directory ->
                        task {
                            let session, calls =
                                prepare store directory [ toolCall "fast"; toolCall "slow"; toolCall "failure" ] None

                            let fast, slow = gates (), gates ()
                            let entered = ConcurrentDictionary<string, bool>()
                            let requests = ConcurrentQueue<TurnRequest>()

                            let adapter =
                                execTool (fun context _ token ->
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
                                        | _ -> return CallOutcome.Failed(Problem.create (body "observed failure"))
                                    })

                            let model =
                                modelTurn (fun _ request _ ->
                                    requests.Enqueue request
                                    Task.FromResult(CallOutcome.Returned(response [])))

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

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                pump execution session (fun () ->
                                                    entered.ContainsKey "fast" && entered.ContainsKey "slow")

                                            let guidance = admitMsg store directory "during" "new guidance"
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

                                            match store.BeginModelStep(request store directory guidance, now ()) with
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

                                            Expect.equal ids.Length 3 "no synthetic pending or duplicate results"
                                            Expect.isTrue (Context.closed next.conversation) "complete native pairing"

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
                                        })
                        })
                testCaseTask "capacity admission rotates across Sessions and fills available slots"
                <| fun () ->
                    task {
                        for capacity in [ 1; 3 ] do
                            do!
                                withStore (fun store directory ->
                                    task {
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

                                        let entries = ConcurrentQueue<SessionId * TaskCompletionSource<unit>>()

                                        let adapter =
                                            execTool (fun context _ token ->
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
                                                while entries.Count < count do
                                                    do! Task.Delay(5, stop.Token)
                                            }

                                        do!
                                            withAsyncCleanup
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
                                                    })
                                                (fun () ->
                                                    task {
                                                        stop.Cancel()
                                                        return! running
                                                    })
                                    })
                    } ]
          testList
              "integration"
              [ testCase "failure accounting uses execution evidence and survives restart"
                <| fun () ->
                    for evidence in
                        [ ExecutionEvidence.NotStarted
                          ExecutionEvidence.Started
                          ExecutionEvidence.Unknown ] do
                        for reported in [ false; true ] do
                            for outcome in [ CallOutcome.Refused; CallOutcome.Failed; CallOutcome.Indeterminate ] do
                                temporarySync (fun directory ->
                                    let error =
                                        { ProviderError.create ProviderErrorKind.Unavailable with
                                            status = Some 503
                                            code = Some "server_error"
                                            requestId = Some "req_accounting"
                                            retryAfter = Some(TimeSpan.FromSeconds 2.0) }

                                    let problem = Problem.provider error evidence (body "provider failed")

                                    let expected, session =
                                        use store = Store.openDirectory directory |> ok
                                        let receipt = admitMsg store directory "evidence" "work"

                                        let _, started =
                                            store.BeginModelStep(request store directory receipt, now ()) |> ok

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

                                    match (reopened.Observations() |> ok |> List.exactlyOne).outcome with
                                    | Some(CallOutcome.Refused saved)
                                    | Some(CallOutcome.Failed saved)
                                    | Some(CallOutcome.Indeterminate saved) ->
                                        Expect.equal saved problem "structured failure survives persistence"
                                    | other -> failtestf "Unexpected persisted outcome %A" other)
                testCase "only a confirmed context rejection requests compaction"
                <| fun () ->
                    for kind in [ ProviderErrorKind.ContextLimit; ProviderErrorKind.RequestTooLarge ] do
                        for evidence in
                            [ ExecutionEvidence.NotStarted
                              ExecutionEvidence.Started
                              ExecutionEvidence.Unknown ] do
                            withStoreSync (fun store directory ->
                                let receipt = admitMsg store directory "size" "work"
                                let _, started = store.BeginModelStep(request store directory receipt, now ()) |> ok

                                let problem =
                                    Problem.provider (ProviderError.create kind) evidence (body "size limit")

                                store.FailTurn(started.id, CallOutcome.Refused problem, now ()) |> ok |> ignore
                                let controls = store.Controls receipt.session |> ok

                                let expected =
                                    kind = ProviderErrorKind.ContextLimit && evidence = ExecutionEvidence.NotStarted

                                Expect.equal
                                    controls.compactRequested
                                    expected
                                    "byte limits and late failures do not request input compaction"

                                Expect.equal controls.paused (not expected) "other failures wait for explicit recovery")
                testCase "a model refusal cannot erase observed usage reservations"
                <| fun () ->
                    for input, output in [ None, None; Some 50000L, None; Some 50000L, Some 60000L ] do
                        withStoreSync (fun store directory ->
                            let receipt = admitMsg store directory "usage" "work"
                            let _, started = store.BeginModelStep(request store directory receipt, now ()) |> ok
                            let reserved = store.BudgetUsage receipt.session |> ok

                            let usage =
                                { ModelUsage.unknown with
                                    inputTokens = input
                                    outputTokens = output }

                            store.ObserveUsage(started.id, usage) |> ok |> ignore

                            store.FailTurn(
                                started.id,
                                CallOutcome.Refused(Problem.create (body "Provider rejected the remaining response.")),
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

                            Expect.equal
                                (store.Observations() |> ok |> List.exactlyOne).usage
                                usage
                                "reported usage remains inspectable")
                storeCase "local child delivery requires a parent assignment" (fun store directory ->
                    let session, _ = prepare store directory [] None
                    let model, _ = store.Calls() |> ok |> List.exactlyOne
                    let observations = store.Observations() |> ok

                    Expect.isError
                        (store.Transact(fun transaction ->
                            ChildMessages.sendNotice transaction session model.id "invalid-root" (body "reply")))
                        "a root has no parent destination"

                    Expect.equal (store.Observations() |> ok) observations "local insertion never schedules execution")
                storeCase
                    "a late unknown read result cannot schedule another execution after cancellation"
                    (fun store directory ->
                        let session, calls = prepare store directory [ toolCall "read" ] None
                        let _, observation = store.StartTool(calls.Head.id, now ()) |> ok
                        ctrl store session "cancel" SessionControl.Cancel

                        let outcome = CallOutcome.Indeterminate(Problem.create (body "late unknown result"))

                        store.CompleteTool(contentLimits, observation.id, outcome, now ())
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.CallState calls.Head.id |> ok)
                            CallState.Blocked
                            "unknown effect remains inspectable without a queued retry"

                        Expect.isEmpty (store.ReadyTools session |> ok) "cancelled read cannot dispatch again")
                testCaseTask
                    "cancel preserves native pairs without waking old work or losing results to a cancelled turn"
                <| fun () ->
                    task {
                        for phase in [ "queued"; "running"; "in-flight-result" ] do
                            do!
                                withStore (fun store directory ->
                                    task {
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

                                            let inFlightReq =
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

                                            reading <- Some(store.BeginModelStep(inFlightReq, now ()) |> ok |> snd)

                                        ctrl store session "cancel" SessionControl.Cancel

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
                                                noTools,
                                                now ()
                                            )
                                            |> ok
                                            |> ignore)

                                        Expect.isFalse
                                            (store.HasUsefulInput session |> ok)
                                            "cancelled results are not a reason to dispatch"

                                        let mutable turns = 0

                                        let model =
                                            modelTurn (fun _ request _ ->
                                                turns <- turns + 1

                                                Expect.isTrue
                                                    (Context.closed request.conversation)
                                                    "new guidance has complete native pairs"

                                                Task.FromResult(CallOutcome.Returned(response [])))

                                        let execution = Execution(store, settings [] model)
                                        do! execution.RunUntilIdle(session, CancellationToken.None)
                                        Expect.equal turns 0 "cancellation never resumes old work"

                                        admitMsg store directory "new" "new task" |> ignore
                                        do! execution.RunUntilIdle(session, CancellationToken.None)
                                        Expect.equal turns 1 "new guidance can safely start another turn"
                                    })
                    }
                storeCase "cancelled model output retains usage and cannot create actions" (fun store directory ->
                    let receipt = admitMsg store directory "first" "work"

                    let call, observation =
                        store.BeginModelStep(request store directory receipt, now ()) |> ok

                    let boundary = ctrlAt store receipt.session "cancel" (now ()) SessionControl.Cancel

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
                    Expect.isFalse controls.compactRequested "cancelled context stop cannot request compaction"
                    Expect.equal controls.outputRepairs 0 "cancelled response cannot charge the next task's repair cap"

                    Expect.equal
                        (store.Calls() |> ok)
                        [ call, CallState.Settled ]
                        "cancelled model is settled rather than blocked"

                    Expect.equal (store.BudgetUsage receipt.session |> ok) 15L "known usage remains charged"

                    Expect.equal
                        (store.SessionState receipt.session |> ok)
                        SessionState.Stopped
                        "cancellation retains a visible stop without starting new work"

                    let history, _ = store.Conversation(receipt.session, contentLimits) |> ok
                    Expect.isEmpty history "cancelled output cannot leave an unpaired native tool call"
                    admitMsg store directory "later" "new task" |> ignore

                    Expect.equal
                        (store.SessionState receipt.session |> ok)
                        SessionState.Runnable
                        "a later message can start fresh work")
                storeTest "budget reservations are atomic and missing usage remains charged" (fun store directory ->
                    task {
                        let receipt = admitMsg store directory "first" "work"
                        ctrl store receipt.session "budget" (SessionControl.Budget 1L)
                        let baseReq = request store directory receipt

                        Expect.isError
                            (store.BeginModelStep(baseReq, now ()))
                            "insufficient budget prevents provider IO"

                        Expect.equal
                            (store.BeginModelStep(baseReq, now ()))
                            (Error DispatchError.BudgetInsufficient)
                            "the scheduler receives the budget precondition without parsing its message"

                        Expect.isEmpty (store.Observations() |> ok) "failed reservation leaves no running observation"

                        do!
                            Execution(store, settings [] emptyModel)
                                .RunUntilIdle(receipt.session, CancellationToken.None)

                        let paused = store.Controls receipt.session |> ok
                        Expect.isTrue paused.budgetPaused "the typed budget precondition pauses provider scheduling"
                        Expect.isFalse paused.paused "budget exhaustion does not pause context composition"
                        Expect.isEmpty (store.Observations() |> ok) "a scheduler reservation failure also rolls back"

                        ctrl store receipt.session "raise" (SessionControl.Budget 100_000L)
                        let call, observation = store.BeginModelStep(baseReq, now ()) |> ok
                        let reserved = store.BudgetUsage receipt.session |> ok
                        Expect.isGreaterThan reserved 8192L "reservation includes prompt and output allowance"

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

                        Expect.isError (store.StartTool(call.id, now ())) "unknown model work is not replayed"

                        ctrl store receipt.session "resume" SessionControl.Resume
                        let fresh, observation = store.BeginModelStep(baseReq, now ()) |> ok
                        Expect.notEqual fresh.id call.id "resume composes a fresh operation"
                        Expect.isSome observation.startedAt "fresh operation records its start"

                        Expect.equal
                            (store.BudgetUsage receipt.session |> ok)
                            (2L * reserved)
                            "a new request reserves additional capacity"
                    })
                storeTest
                    "unknown tool results retain pairing without replay or blocking a new action"
                    (fun store directory ->
                        task {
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
                                modelTurn (fun _ request _ ->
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

                                    Expect.contains results "sibling" "sibling result reaches the same request"

                                    Task.FromResult(
                                        CallOutcome.Returned(
                                            response (if turns = 1 then [ toolCall "inspect" ] else [])
                                        )
                                    ))

                            let execution = Execution(store, settings [ adapter ] model)
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            do! execution.RunUntilIdle(session, stop.Token)

                            Expect.equal
                                (Seq.toList executed)
                                [ "unknown"; "sibling"; "inspect" ]
                                "unknown action is not replayed and does not block a new inspection"

                            Expect.equal
                                (store.CallState calls.Head.id |> ok)
                                CallState.Blocked
                                "original uncertainty stays inspectable"
                        })
                testCaseTask "restart refuses queued tools and retains unknown outcomes until explicit resume"
                <| fun () ->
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
                                execTool (fun _ _ _ ->
                                    executed <- executed + 1
                                    Task.FromResult(CallOutcome.Returned None))

                            let model =
                                modelTurn (fun _ request _ ->
                                    observed.Add request
                                    Task.FromResult(CallOutcome.Returned(response [])))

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

                            admitMsg store directory "guidance" "Inspect before taking another action."
                            |> ignore

                            do! execution.RunUntilIdle(session, CancellationToken.None)
                            Expect.equal executed 0 "neither external action is replayed"
                            Expect.isEmpty observed "guidance alone does not resume interrupted execution"

                            ctrl store session "resume" SessionControl.Resume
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

                            Expect.equal
                                (store.Observations()
                                 |> ok
                                 |> List.filter (fun observation -> observation.id = calls[1].id))
                                    .Length
                                0
                                "queued refusal does not invent an execution"
                        })
                storeTest
                    "failed model requests require resume and use a fresh request identity"
                    (fun store directory ->
                        task {
                            let receipt = admitMsg store directory "first" "Start work."
                            let seen = ResizeArray<TurnRequest>()

                            let model =
                                modelTurn (fun _ request _ ->
                                    seen.Add request

                                    if seen.Count = 1 then
                                        Task.FromResult(
                                            CallOutcome.Refused(Problem.create (body "Provider unavailable."))
                                        )
                                    else
                                        Task.FromResult(CallOutcome.Returned(response [])))

                            let execution = Execution(store, settings [] model)
                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                            Expect.equal seen.Count 1 "a refusal does not replay the request"
                            Expect.isTrue (store.Controls receipt.session |> ok).paused "failure suspends execution"

                            let guidance = admitMsg store directory "second" "Use this new constraint."
                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                            Expect.equal seen.Count 1 "new guidance remains queued while paused"

                            ctrl store receipt.session "resume" SessionControl.Resume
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

                            Expect.isTrue
                                (observations
                                 |> List.groupBy _.id
                                 |> List.forall (fun (_, records) -> records.Length = 1))
                                "no generic retry observation was created"
                        })
                testCaseTask "startup preserves old pending guidance but accepts work in an idle Session"
                <| fun () ->
                    temporary (fun directory ->
                        task {
                            let! pending, idle =
                                task {
                                    use original = Store.openDirectory directory |> ok
                                    let pending = admitMsg original directory "pending" "Retained work."
                                    let idle = admitIn original directory "idle" "idle" "Complete now."

                                    do!
                                        Execution(original, settings [] emptyModel)
                                            .RunUntilIdle(idle.session, CancellationToken.None)

                                    return pending, idle
                                }

                            use store = Store.openDirectory directory |> ok
                            let execution = Execution(store, settings [] emptyModel)
                            execution.Recover()

                            Expect.isTrue (store.Controls pending.session |> ok).paused "retained work requires resume"
                            Expect.isFalse (store.Controls idle.session |> ok).paused "an idle Session remains usable"
                            admitIn store directory "idle" "new" "New work." |> ignore
                            do! execution.RunUntilIdle(idle.session, CancellationToken.None)
                            Expect.isEmpty (store.PendingInputs idle.session |> ok) "new authorized work completes"
                            Expect.isNonEmpty (store.PendingInputs pending.session |> ok) "old guidance is retained"
                        }) ] ]
