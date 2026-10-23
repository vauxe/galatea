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

let private source =
    { principal = "operator"
      channel = "local"
      origin = InputOrigin.Principal }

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
      tools = set [ "work" ]
      readScope = []
      writeScope = [] }

let private message directory id text =
    { requestId = id
      selector = "main"
      requestedWorkdir = None
      source = source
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

let private request (store: Store) directory (receipt: MessageReceipt) =
    { session = receipt.session
      binding = binding directory
      prefix = body "instructions"
      purpose = ModelPurpose.Respond
      prefixDigest = "prefix"
      tools = [ declaration ]
      conversation =
        store.PendingInputs receipt.session
        |> ok
        |> List.filter (fun input -> input.id = receipt.input)
        |> Transcript.appendInputs []
      envelopes = []
      inputs = [ receipt.input ] }

let private temporary action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-scheduling-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        action directory
    finally
        Directory.Delete(directory, true)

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
      compactionModel = None
      tools = tools
      toolPublication = ToolPublicationPolicy.empty
      prefix = fun _ -> body "instructions"
      presentation = fun _ -> None
      notify = ignore
      clock = now
      attemptTimeout = TimeSpan.FromSeconds 5.0
      inlineResultBytes = 2048L
      resultWindow = TimeSpan.FromSeconds 1.0
      limits = ExecutionLimits.defaults }

let private emptyModel =
    { adapter = "model-v1"
      turn = fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response [])) }

let private tool policy key execute =
    { declaration = declaration
      isAvailable = fun _ -> true
      bind = ToolAdapter.binding ("work-v1") policy (key)
      reconcile = None
      execute = execute }

let private prepareSession (store: Store) directory selector items policy key =
    let receipt =
        store.AdmitMessage(
            contentLimits,
            { message directory selector "work" with
                selector = selector }
        )
        |> ok

    let _, attempt =
        store.ClaimTurn(request store directory receipt, "model-v1", now ()) |> ok

    let _, calls, _ =
        store.CommitTurn(contentLimits, attempt.id, response items, (fun _ _ -> Ok("work-v1", policy, key)), now ())
        |> ok

    receipt.session, calls

let private prepare store directory items policy key =
    prepareSession store directory "main" items policy key

let private prepareGoalCall (store: Store) directory =
    let receipt =
        store.AdmitMessage(contentLimits, message directory "goal-deadline" "work")
        |> ok

    store.ApplyControl(
        contentLimits,
        receipt.session,
        "goal",
        source,
        SessionControl.Goal(
            0L,
            Some
                { objective = exact "Finish work"
                  requiredChecks = Set.empty
                  deadline = Some(Instant 100L) }
        ),
        Instant 1L
    )
    |> ok
    |> ignore

    let inputs = store.PendingInputs receipt.session |> ok

    let _, attempt =
        store.ClaimTurn(
            { request store directory receipt with
                inputs = inputs |> List.map _.id
                conversation = Transcript.appendInputs [] inputs },
            "model-v1",
            Instant 1L
        )
        |> ok

    let _, calls, _ =
        store.CommitTurn(
            contentLimits,
            attempt.id,
            response [ toolCall "deadline" ],
            (fun _ _ -> Ok("work-v1", ReplayPolicy.AtMostOnce, None)),
            Instant 2L
        )
        |> ok

    receipt.session, calls.Head

let tests =
    testList
        "scheduling"
        [ testList
              "e2e"
              [ testCase "storage failure inside a tool stops dispatch without recording a refusal"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let _, calls =
                            prepare store directory [ toolCall "failure" ] ReplayPolicy.AtMostOnce None

                        let adapter =
                            tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ ->
                                task {
                                    store.Transact(fun transaction ->
                                        StoreRecords.scalar transaction "SELECT * FROM missing_table;" [] |> ignore)
                                    |> ok

                                    return CallOutcome.Returned(ToolOutput.Content None)
                                })

                        let execution = Execution(store, settings [ adapter ] emptyModel)
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 3.)
                        let mutable failure = false

                        try
                            execution.Run(stop.Token).GetAwaiter().GetResult()
                        with
                        | :? StoreFailure -> failure <- true
                        | :? AggregateException as errors ->
                            failure <-
                                errors.Flatten().InnerExceptions
                                |> Seq.exists (fun error -> error :? StoreFailure)

                        Expect.isTrue failure "the host observes the infrastructure failure"

                        let attempts =
                            store.Attempts()
                            |> ok
                            |> List.filter (fun attempt -> attempt.call = calls.Head.id)

                        Expect.all attempts (fun attempt -> attempt.outcome.IsNone) "no false tool outcome commits")
                testCase "Session status remains coherent while model work commits"
                <| fun () ->
                    temporary (fun directory ->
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
                                            store.AdmitMessage(contentLimits, message directory (string index) "work")
                                            |> ok

                                    let _, attempt =
                                        store.ClaimTurn(request store directory receipt, "model-v1", now ()) |> ok

                                    Thread.Yield() |> ignore

                                    store.CommitTurn(
                                        contentLimits,
                                        attempt.id,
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
                            mixed <- mixed || ((status.state = "running") <> (status.runningCalls = 1))
                            samples <- samples + 1

                        writer.GetAwaiter().GetResult()
                        Expect.isGreaterThan samples 0 "reader overlaps the writer"
                        Expect.isFalse mixed "a status contains facts from one committed state")
                testCase "storage failure during claim stops execution without provider IO or a context pause"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "work" "work") |> ok

                        store.Transact(fun transaction ->
                            StoreRecords.execute
                                transaction
                                "CREATE TEMP TRIGGER refuse_claim BEFORE INSERT ON attempts BEGIN SELECT RAISE(ABORT, 'injected claim failure'); END;"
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

                        Expect.throwsT<StoreFailure>
                            (fun () -> execution.Run(stop.Token).GetAwaiter().GetResult())
                            "claim storage failure exits the scheduler"

                        Expect.equal calls 0 "no adapter ran"

                        Expect.isFalse
                            (store.Controls receipt.session |> ok).paused
                            "failure was not relabelled as a context problem"

                        Expect.isEmpty (store.ActiveCalls() |> ok) "failed claim rolled back")
                testCase "goal deadlines reject claims while permitting reconciliation and outcome delivery"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let session, call = prepareGoalCall store directory

                        Expect.equal
                            (store.CallDeadline call.id |> ok)
                            (Some(Instant 100L))
                            "the Call retains its goal deadline"

                        Expect.isError
                            (store.ClaimCall(contentLimits, call.id, Instant 100L))
                            "claim checks expiry without a scheduler scan"

                        let _, attempt = store.ClaimCall(contentLimits, call.id, Instant 99L) |> ok

                        store.CompleteCall(
                            contentLimits,
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.create (body "Unknown effect.")),
                            Instant 99L
                        )
                        |> ok
                        |> ignore

                        let _, reconciliation =
                            store.ClaimReconciliation(call.id, "work-v1", Instant 100L) |> ok

                        Expect.equal reconciliation.kind AttemptKind.Reconcile "expired work can still be reconciled"

                        store.CompleteCall(
                            contentLimits,
                            reconciliation.id,
                            CallOutcome.Returned(ToolOutput.Content None),
                            Instant 100L
                        )
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (store.ExpireGoal(session, contentLimits, Instant 100L) |> ok)
                            "expiry commits without a delivery Call"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Failed
                            "terminal state is available while dispatch is stopped")
                testCase "current goal deadlines constrain Calls from earlier revisions"
                <| fun () ->
                    for deadline, claimAt, permitted in
                        [ Some(Instant 100L), Instant 100L, false
                          Some(Instant 50L), Instant 50L, false
                          Some(Instant 200L), Instant 100L, true
                          None, Instant 300L, true ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok
                            let session, call = prepareGoalCall store directory

                            let definition =
                                deadline
                                |> Option.map (fun deadline ->
                                    { objective = exact "Updated objective"
                                      requiredChecks = Set.empty
                                      deadline = Some deadline })

                            store.ApplyControl(
                                contentLimits,
                                session,
                                "revise",
                                source,
                                SessionControl.Goal(1L, definition),
                                Instant 3L
                            )
                            |> ok
                            |> ignore

                            Expect.equal
                                (store.CallDeadline call.id |> ok)
                                deadline
                                "the current goal governs old unfinished work"

                            Expect.equal
                                (store.ClaimCall(contentLimits, call.id, claimAt) |> Result.isOk)
                                permitted
                                "revision cannot silently remove the deadline")
                testCase "goal expiry retires older work and permits a new ordinary task"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let session, call = prepareGoalCall store directory

                        store.ApplyControl(
                            contentLimits,
                            session,
                            "revise",
                            source,
                            SessionControl.Goal(
                                1L,
                                Some
                                    { objective = exact "Updated objective"
                                      requiredChecks = Set.empty
                                      deadline = Some(Instant 100L) }
                            ),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        store.ExpireGoal(session, contentLimits, Instant 100L) |> ok |> ignore

                        Expect.isTrue
                            (store.CallCancelled call.id |> ok)
                            "expiry retires work from the earlier revision"

                        Expect.isError
                            (store.ClaimCall(contentLimits, call.id, Instant 101L))
                            "failed goal state cannot release old work"

                        let next =
                            store.AdmitMessage(contentLimits, message directory "new-task" "New ordinary task.")
                            |> ok

                        let inputs = store.PendingInputs session |> ok
                        let history, envelopes = store.Conversation(session, contentLimits) |> ok

                        let request =
                            { request store directory next with
                                inputs = inputs |> List.map _.id
                                conversation = Transcript.appendInputs history inputs
                                envelopes = envelopes }

                        Expect.isOk
                            (store.ClaimTurn(request, "model-v1", Instant 101L))
                            "the finished goal does not constrain new user work")
                testCase "a shortened goal deadline cancels a running tool without proving physical termination"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let session, call = prepareGoalCall store directory

                        let revise id due =
                            store.ApplyControl(
                                contentLimits,
                                session,
                                id,
                                source,
                                SessionControl.Goal(
                                    (store.Goal session |> ok |> Option.get).revision,
                                    Some
                                        { objective = exact "Keep working"
                                          requiredChecks = Set.empty
                                          deadline = Some(Instant due) }
                                ),
                                Instant 3L
                            )
                            |> ok
                            |> ignore

                        revise "extend" 30000L
                        let started, cancelled = gates (), gates ()

                        let physical =
                            TaskCompletionSource<CallOutcome<ToolOutput>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let mutable current = 10L

                        let adapter =
                            tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ token ->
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
                            execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            started.Task.WaitAsync(TimeSpan.FromSeconds 3.0).GetAwaiter().GetResult()
                            revise "shorten" 20L
                            Interlocked.Exchange(&current, 20L) |> ignore

                            execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            cancelled.Task.WaitAsync(TimeSpan.FromSeconds 3.0).GetAwaiter().GetResult()
                            execution.Drain().GetAwaiter().GetResult()

                            Expect.isFalse
                                physical.Task.IsCompleted
                                "the cancellation signal does not establish physical termination"


                            let attempt =
                                store.Attempts() |> ok |> List.find (fun attempt -> attempt.call = call.id)

                            match attempt.outcome with
                            | Some(CallOutcome.Indeterminate _) -> ()
                            | outcome -> failtestf "Expected an unknown external outcome, got %A" outcome
                        finally
                            physical.TrySetResult(CallOutcome.Returned(ToolOutput.Content None)) |> ignore)
                testCase "cancellation before reconciliation preserves the original unknown effect"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "unknown" ] ReplayPolicy.AtMostOnce None

                        let call = calls.Head
                        let _, attempt = store.ClaimCall(contentLimits, call.id, now ()) |> ok

                        store.CompleteCall(
                            contentLimits,
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.create (body "Unknown effect.")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        use stop = new CancellationTokenSource()
                        let mutable invoked = false

                        let adapter =
                            { tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ ->
                                  failtest "Execution must not repeat.") with
                                reconcile =
                                    Some(fun _ _ _ ->
                                        invoked <- true
                                        Task.FromResult(CallOutcome.Returned(ToolOutput.Content None))) }

                        let configuration =
                            { settings [ adapter ] emptyModel with
                                notify =
                                    function
                                    | RuntimeEvent.CallChanged(_, Some attempt, CallState.Running) when
                                        attempt.kind = AttemptKind.Reconcile
                                        ->
                                        stop.Cancel()
                                    | _ -> () }

                        let execution = Execution(store, configuration)

                        try
                            execution.Step(session, stop.Token).GetAwaiter().GetResult() |> ignore
                        with :? OperationCanceledException ->
                            ()

                        execution.Drain().GetAwaiter().GetResult()
                        Expect.isFalse invoked "the cancelled reconciliation adapter did not start"

                        let reconciliation =
                            store.Attempts()
                            |> ok
                            |> List.find (fun attempt -> attempt.kind = AttemptKind.Reconcile)

                        match reconciliation.outcome with
                        | Some(CallOutcome.Indeterminate problem) ->
                            Expect.equal
                                problem.kind
                                ProblemKind.Interrupted
                                "unstarted observation can be retried within the interruption limit"
                        | outcome -> failtestf "Expected the original action to remain unknown, got %A" outcome

                        Expect.isTrue
                            (store.ActiveCalls()
                             |> ok
                             |> List.exists (fun (active, state) -> active.id = call.id && state = "blocked"))
                            "cancelling observation cannot settle the action"

                        Expect.isOk
                            (store.ClaimReconciliation(call.id, "work-v1", now ()))
                            "interruption permits another observation without repeating the action")
                testCase "a deadline crossed after claim prevents adapter invocation"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let session, call = prepareGoalCall store directory
                        let mutable current = 99L
                        let mutable invoked = 0

                        let adapter =
                            tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ ->
                                Interlocked.Increment(&invoked) |> ignore
                                Task.FromResult(CallOutcome.Returned(ToolOutput.Content None)))

                        let settings =
                            { settings [ adapter ] emptyModel with
                                clock = fun () -> Instant(Interlocked.Read(&current))
                                notify =
                                    function
                                    | RuntimeEvent.CallChanged(started, Some _, CallState.Running) when
                                        started.id = call.id
                                        ->
                                        Interlocked.Exchange(&current, 100L) |> ignore
                                    | _ -> () }

                        let execution = Execution(store, settings)

                        execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                        |> ignore

                        execution.Drain().GetAwaiter().GetResult()
                        Expect.equal invoked 0 "no external action starts after the deadline")
                testCase "scheduler candidates omit idle history and retain new and cancelled running work"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        for index in 1..8 do
                            prepareSession store directory (string index) [] ReplayPolicy.Repeatable None
                            |> ignore

                        Expect.isEmpty (store.SchedulingSessions() |> ok) "idle open Sessions need no dispatch scan"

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

                        let _, attempt =
                            store.ClaimTurn(request store directory receipt, "model-v1", now ()) |> ok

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

                        store.CommitTurn(contentLimits, attempt.id, response [], (fun _ _ -> Error "No tools"), now ())
                        |> ok
                        |> ignore

                        Expect.isEmpty
                            (store.SchedulingSessions() |> ok)
                            "settled cancelled work needs no further scan")
                testCase "scheduler candidates retain future timers after their receipt is consumed"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let timerBinding =
                            { binding directory with
                                tools = set [ "timer" ] }

                        let timerDeclaration = { declaration with name = "timer" }

                        let receipt =
                            store.AdmitMessage(
                                contentLimits,
                                { message directory "timer" "remind me" with
                                    binding = timerBinding }
                            )
                            |> ok

                        let turnRequest =
                            { request store directory receipt with
                                binding = timerBinding
                                tools = [ timerDeclaration ] }

                        let _, turn = store.ClaimTurn(turnRequest, "model-v1", now ()) |> ok

                        let _, calls, _ =
                            store.CommitTurn(
                                contentLimits,
                                turn.id,
                                response
                                    [ ModelItem.ToolCall
                                          { providerCallId = "timer"
                                            name = "timer"
                                            arguments = exact "{}" } ],
                                (fun _ _ -> Ok("work-v1", ReplayPolicy.Repeatable, None)),
                                now ()
                            )
                            |> ok

                        let _, timer = store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok
                        let (Instant current) = now ()
                        let due = Instant(current + 60000L)
                        store.ScheduleTimer(contentLimits, calls.Head.id, due, body "wake later") |> ok

                        store.CompleteCall(
                            contentLimits,
                            timer.id,
                            CallOutcome.Returned(ToolOutput.Content None),
                            now ()
                        )
                        |> ok
                        |> ignore

                        store.AdmitMessage(
                            contentLimits,
                            { message directory "timer-acknowledgement" "Keep the reminder scheduled." with
                                binding = timerBinding }
                        )
                        |> ok
                        |> ignore

                        let inputs = store.PendingInputs receipt.session |> ok
                        let history, envelopes = store.Conversation(receipt.session, contentLimits) |> ok

                        let _, acknowledgement =
                            store.ClaimTurn(
                                { turnRequest with
                                    inputs = inputs |> List.map _.id
                                    conversation = Transcript.appendInputs history inputs
                                    envelopes = envelopes },
                                "model-v1",
                                now ()
                            )
                            |> ok

                        store.CommitTurn(
                            contentLimits,
                            acknowledgement.id,
                            response [],
                            (fun _ _ -> Error "No tools"),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.isFalse (store.HasUsefulInput receipt.session |> ok) "the timer receipt was consumed"

                        Expect.isEmpty
                            (store.PendingInputs receipt.session |> ok)
                            "the acknowledgement consumed the receipt and new message"

                        Expect.isEmpty (store.ActiveCalls() |> ok) "the timer has no active Call"

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ receipt.session ]
                            "a future timer must still be scanned"

                        Expect.equal
                            (store.DeliverDueTimers(receipt.session, Instant current) |> ok)
                            0
                            "the timer is not early"

                        Expect.equal (store.DeliverDueTimers(receipt.session, due) |> ok) 1 "the timer becomes due"

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ receipt.session ]
                            "delivery replaces deferred work with useful input")
                testCase "scheduler candidates retain natural goal stops without pending input"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "goal" "work") |> ok

                        let (Instant current) = now ()

                        store.ApplyControl(
                            contentLimits,
                            receipt.session,
                            "set-goal",
                            source,
                            SessionControl.Goal(
                                0L,
                                Some
                                    { objective = exact "Finish work"
                                      requiredChecks = Set.empty
                                      deadline = Some(Instant(current + 60000L)) }
                            ),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let inputs = store.PendingInputs receipt.session |> ok

                        let _, attempt =
                            store.ClaimTurn(
                                { request store directory receipt with
                                    inputs = inputs |> List.map _.id
                                    conversation = Transcript.appendInputs [] inputs },
                                "model-v1",
                                now ()
                            )
                            |> ok

                        store.CommitTurn(contentLimits, attempt.id, response [], (fun _ _ -> Error "No tools"), now ())
                        |> ok
                        |> ignore

                        Expect.isFalse (store.HasUsefulInput receipt.session |> ok) "the model consumed all guidance"
                        Expect.isEmpty (store.ActiveCalls() |> ok) "the model stopped"

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ receipt.session ]
                            "the goal still needs continuation and deadline checks"

                        Expect.isSome
                            (store.PrepareGoalWork(receipt.session, contentLimits) |> ok)
                            "the candidate produces its bounded continuation")
                testCase "host liveness includes queued work and future retries but excludes paused work"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "queued" ] ReplayPolicy.Repeatable None

                        let execution =
                            Execution(
                                store,
                                settings
                                    [ tool ReplayPolicy.Repeatable (fun _ _ -> Ok None) (fun _ _ _ ->
                                          Task.FromResult(CallOutcome.Returned(ToolOutput.Content None))) ]
                                    emptyModel
                            )

                        Expect.isTrue execution.HasPendingWork "admitted tool can run without another client"

                        Expect.equal
                            (store.CallReadiness(calls.Head, now ()) |> ok)
                            CallReadiness.Ready
                            "queued work is ready"

                        Expect.isTrue execution.IsBusy "ready work keeps EOF waiting"

                        let _, attempt = store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok

                        Expect.equal
                            (store.CallReadiness(calls.Head, now ()) |> ok)
                            CallReadiness.Running
                            "claim changes readiness atomically"

                        let (Instant current) = now ()

                        store.CompleteCall(
                            contentLimits,
                            attempt.id,
                            CallOutcome.RetryAt(Instant(current + 60000L), Problem.create (body "Retry later.")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.isTrue execution.HasPendingWork "a future retry still requires the host"
                        Expect.isFalse execution.IsBusy "a future retry is distinct from immediate work"

                        Expect.equal
                            (store.CallReadiness(calls.Head, now ()) |> ok)
                            (CallReadiness.Scheduled(Instant(current + 60000L)))
                            "retry keeps its due time"

                        Expect.isEmpty (store.EligibleCalls(session, now ()) |> ok) "dispatch uses the same readiness"

                        Expect.isError
                            (store.ClaimCall(contentLimits, calls.Head.id, now ()))
                            "claim rechecks retry timing"

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ session ]
                            "future retries stay in the candidate set"

                        store.ApplyControl(contentLimits, session, "pause", source, SessionControl.Pause, now ())
                        |> ok
                        |> ignore

                        Expect.isFalse execution.HasPendingWork "paused retry cannot advance"

                        match store.CallReadiness(calls.Head, now ()) |> ok with
                        | CallReadiness.Blocked _ -> ()
                        | other -> failtestf "Paused work must be blocked, got %A" other

                        Expect.equal
                            (store.SchedulingSessions() |> ok)
                            [ session ]
                            "dispatch retains authority over paused candidates")
                testCase "claimed tools stay busy before worker registration"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "queued" ] ReplayPolicy.Repeatable None

                        let mutable current: Execution option = None
                        let observed = ResizeArray<string * bool * bool>()

                        let configuration =
                            { settings
                                  [ tool ReplayPolicy.Repeatable (fun _ _ -> Ok None) (fun _ _ _ ->
                                        Task.FromResult(CallOutcome.Returned(ToolOutput.Content None))) ]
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
                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()

                        Expect.equal
                            (Seq.toList observed)
                            [ "running", true, true ]
                            "a committed claim keeps both host work queries active"

                        Expect.isFalse execution.IsBusy "completed work releases the host"
                        Expect.isFalse execution.HasPendingWork "no future work remains")
                testCase "a running scheduler rejects another driver and permits live state queries"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                        let execution = Execution(store, settings [] emptyModel)
                        let host = execution.Run(stop.Token)

                        let rejected drive =
                            let mutable error = ""

                            try
                                drive ()
                            with :? InvalidOperationException as failure ->
                                error <- failure.Message

                            Expect.stringContains error "active scheduler owner" "concurrent driving fails immediately"

                        try
                            rejected (fun () ->
                                execution.Step(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore)

                            rejected (fun () ->
                                execution
                                    .RunUntilIdle(receipt.session, CancellationToken.None)
                                    .GetAwaiter()
                                    .GetResult())

                            rejected (fun () -> execution.Drain().GetAwaiter().GetResult())
                            rejected execution.Recover
                            execution.IsBusy |> ignore
                            execution.HasPendingWork |> ignore
                            execution.EstimateContext receipt.session |> ignore
                        finally
                            stop.Cancel()

                            try
                                host.GetAwaiter().GetResult()
                            with :? OperationCanceledException ->
                                ()

                            execution.Drain().GetAwaiter().GetResult()

                        execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult())
                testCase "run cancellation commits a returned model result before releasing ownership"
                <| fun () ->
                    temporary (fun directory ->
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
                        execution.Run(stop.Token).WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
                        let attempts = store.Attempts() |> ok
                        Expect.equal attempts.Length 1 "only one provider attempt was started"
                        Expect.isSome attempts.Head.completedAt "Run committed the returned result during cleanup"
                        Expect.equal attempts.Head.usage (response []).usage "known usage survives cancellation"
                        Expect.equal calls 1 "cleanup does not repeat provider IO")
                testCase "run retains a scheduler failure while committing already returned work"
                <| fun () ->
                    for failure in
                        [ InvalidOperationException("scheduler failed") :> exn
                          OperationCanceledException("foreign cancellation", CancellationToken(true)) :> exn ] do
                        temporary (fun directory ->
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
                                execution.Run(stop.Token).WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
                            with error ->
                                observed <- Some error

                            Expect.isTrue
                                (obj.ReferenceEquals(observed.Value, failure))
                                "the primary failure is preserved"

                            let attempts = store.Attempts() |> ok
                            Expect.equal attempts.Length 1 "cleanup keeps the original Attempt"
                            Expect.isSome attempts.Head.completedAt "scheduler failure still commits returned work"
                            Expect.equal calls 1 "cleanup does not repeat provider IO")
                testCase "run joins work and preserves scheduler and cancellation callback failures"
                <| fun () ->
                    temporary (fun directory ->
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
                                        cancellation.Register(fun () -> invalidOp "cancellation callback failed")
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

                        let execution = Execution(store, configuration)
                        let mutable observed: AggregateException option = None

                        try
                            let host = execution.Run(stop.Token)
                            entered.Task.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                            execution.Wake()
                            host.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
                        with :? AggregateException as error ->
                            observed <- Some error

                        let errors = observed.Value.Flatten().InnerExceptions
                        Expect.isTrue (obj.ReferenceEquals(errors[0], primary)) "scheduler failure remains first"

                        Expect.isTrue
                            (errors
                             |> Seq.exists (fun error -> error.Message = "cancellation callback failed"))
                            "cleanup preserves the callback failure"

                        let attempts = store.Attempts() |> ok
                        Expect.isSome attempts.Head.completedAt "callback failure does not skip result collection"
                        pending.TrySetResult(CallOutcome.Returned(response [])) |> ignore)
                testCase "run recovery rejection leaves prior active work untouched"
                <| fun () ->
                    temporary (fun directory ->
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
                                        cancellation.Register(fun () -> Interlocked.Increment(&cancelled) |> ignore)
                                        |> ignore

                                        entered.TrySetResult() |> ignore
                                        pending.Task }

                        let execution = Execution(store, settings [] model)

                        try
                            (pump execution receipt.session (fun () -> entered.Task.IsCompleted))
                                .GetAwaiter()
                                .GetResult()

                            let original = store.Attempts() |> ok
                            let mutable rejected = false

                            try
                                execution.Run(CancellationToken.None).GetAwaiter().GetResult()
                            with :? InvalidOperationException as error ->
                                rejected <- error.Message.Contains "Recovery requires"

                            Expect.isTrue rejected "Run rejects recovery over existing in-memory work"

                            Expect.equal
                                (store.Attempts() |> ok)
                                original
                                "rejected recovery does not alter the Attempt"

                            Expect.equal (Volatile.Read(&cancelled)) 0 "rejected startup does not invoke cleanup"
                        finally
                            pending.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                            execution.Drain().GetAwaiter().GetResult())
                testCase "run cancellation waits for source preparation without a separate drain"
                <| fun () ->
                    temporary (fun directory ->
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

                        try
                            Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 3.0)) "source callback entered"
                            stop.Cancel()
                            Expect.isFalse host.IsCompleted "Run owns cleanup until source IO stops"
                        finally
                            release.Set()
                            stop.Cancel()
                            host.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()

                        Expect.equal (Volatile.Read(&finished)) 1 "source IO finished before Run returned")
                testCase "run recovers abandoned attempts even when scheduling is already cancelled"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                        let _, attempt =
                            store.ClaimTurn(request store directory receipt, "model-v1", now ()) |> ok

                        let execution = Execution(store, settings [] emptyModel)
                        execution.Run(CancellationToken(true)).GetAwaiter().GetResult()

                        let recovered =
                            store.Attempts() |> ok |> List.find (fun current -> current.id = attempt.id)

                        Expect.isSome recovered.completedAt "Run recovered the abandoned Attempt before stopping"
                        Expect.notEqual recovered.outcome None "recovery records the unknown external outcome")
                testCase "commit notifications can read state but cannot reenter the scheduler"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                        let mutable current: Execution option = None
                        let mutable rejections = 0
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
                                        | RuntimeEvent.CallChanged(_, Some attempt, _) when attempt.completedAt.IsSome ->
                                            sawCommitted <-
                                                (store.Attempts()
                                                 |> ok
                                                 |> List.find (fun stored -> stored.id = attempt.id))
                                                    .completedAt.IsSome

                                            try
                                                execution
                                                    .Step(receipt.session, CancellationToken.None)
                                                    .GetAwaiter()
                                                    .GetResult()
                                                |> ignore
                                            with :? InvalidOperationException ->
                                                rejections <- rejections + 1
                                        | _ -> () }

                        let execution = Execution(store, configuration)
                        current <- Some execution
                        execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.isTrue sawCommitted "the notification observes an already committed Attempt"
                        Expect.equal rejections 1 "a notification cannot become another scheduling owner"
                        Expect.isFalse execution.IsBusy "the completion scan finishes before idle is reported")
                testCase "slow request files do not block another Session in the host loop"
                <| fun () ->
                    for slowSource in [ "prefix"; "presentation" ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok
                            let slow = store.AdmitMessage(contentLimits, message directory "slow" "work") |> ok

                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                            let fastEntered = gates ()

                            let wait (session: Session) source =
                                if session.id = slow.session && source = slowSource then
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
                                            wait session "prefix"
                                            body "instructions"
                                    presentation =
                                        fun session ->
                                            wait session "presentation"
                                            Some(body "notes")
                                    limits =
                                        { ExecutionLimits.defaults with
                                            maxRunningCalls = 1
                                            maxProviderTurns = 1 } }

                            let execution = Execution(store, configuration)
                            let host = Task.Run(fun () -> execution.Run(stop.Token) :> Task)

                            try
                                Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.0)) "slow file preparation entered"

                                store.AdmitMessage(
                                    contentLimits,
                                    { message directory "fast" "work" with
                                        selector = "fast" }
                                )
                                |> ok
                                |> ignore

                                execution.Wake()

                                Expect.isTrue
                                    (fastEntered.Task.Wait(TimeSpan.FromSeconds 5.0))
                                    "the host dispatches another Session before the slow files finish"

                                Expect.isFalse release.IsSet "the slow preparation remains blocked"
                                Expect.isTrue execution.HasPendingWork "physical file preparation keeps the host alive"

                                Expect.isNone
                                    (execution.EstimateContext slow.session)
                                    "queries do not trigger file reads"
                            finally
                                release.Set()
                                stop.Cancel()

                                try
                                    host.GetAwaiter().GetResult()
                                with :? OperationCanceledException ->
                                    ()

                                execution.Drain().GetAwaiter().GetResult())
                testCase "a failed preparation from an old binding cannot pause its replacement"
                <| fun () ->
                    temporary (fun directory ->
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

                        try
                            Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.0)) "old preparation entered"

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
                            Expect.isTrue (driving.Wait(TimeSpan.FromSeconds 5.0)) "the replacement runs to idle"
                            driving.GetAwaiter().GetResult()

                            Expect.equal
                                (List.ofSeq dispatched)
                                [ "replacement" ]
                                "only current sources reach a provider"

                            Expect.isFalse (store.Controls receipt.session |> ok).paused "old IO failure is discarded"
                        finally
                            release.Set()
                            stop.Cancel()

                            try
                                driving.GetAwaiter().GetResult()
                            with :? OperationCanceledException ->
                                ()

                            execution.Drain().GetAwaiter().GetResult())
                testCase "cancel pause and close discard completed preparations without keeping the host alive"
                <| fun () ->
                    for control in [ SessionControl.Cancel; SessionControl.Pause; SessionControl.Close ] do
                        temporary (fun directory ->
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

                            try
                                execution.Step(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore

                                Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.0)) "preparation entered"

                                store.ApplyControl(contentLimits, receipt.session, "stop", source, control, now ())
                                |> ok
                                |> ignore

                                release.Set()
                                execution.RunUntilIdle(receipt.session, stop.Token).GetAwaiter().GetResult()
                                Expect.isEmpty (store.Attempts() |> ok) "stopped preparation cannot claim provider IO"
                                Expect.isFalse execution.HasPendingWork "completed unused preparation is removed"
                            finally
                                release.Set()
                                execution.Drain().GetAwaiter().GetResult())
                testCase "context estimates reuse prepared values and immediately reject changed authority"
                <| fun () ->
                    temporary (fun directory ->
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

                        execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                        let estimate = execution.EstimateContext receipt.session
                        Expect.isSome estimate "an idle Session retains its latest prepared request estimate"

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

                        execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()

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

                        Expect.isNone
                            (execution.EstimateContext receipt.session)
                            "a cancel boundary invalidates immediately")
                testCase "ordinary failures cannot imitate typed dispatch decisions"
                <| fun () ->
                    for detail in
                        [ "Request context changed before dispatch."
                          "Token budget cannot cover the next Attempt." ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let receipt =
                                store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                            let configuration =
                                { settings [] emptyModel with
                                    prefix = fun _ -> invalidOp detail }

                            let execution = Execution(store, configuration)

                            execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()

                            let controls = store.Controls receipt.session |> ok
                            Expect.isTrue controls.paused "a composition failure pauses the context"
                            Expect.isFalse controls.budgetPaused "only an actual budget precondition pauses the budget"
                            Expect.isEmpty (store.Attempts() |> ok) "no provider IO is claimed")
                testCase "one host round scans child reports once and standalone steps continue the scan"
                <| fun () ->
                    temporary (fun directory ->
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
                            store.ClaimTurn(
                                { request store directory parent with
                                    binding = admission.binding
                                    tools = [ delegateDeclaration ] },
                                "model-v1",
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
                                contentLimits,
                                turn.id,
                                response items,
                                (fun _ _ -> Ok("delegate-v1", ReplayPolicy.Repeatable, None)),
                                now ()
                            )
                            |> ok

                        let children =
                            calls
                            |> List.map (fun call ->
                                let _, attempt = store.ClaimCall(contentLimits, call.id, now ()) |> ok

                                let child =
                                    store.StartChild(
                                        contentLimits,
                                        call.id,
                                        { objective = exact "Produce a useful result."
                                          inputs = body "Selected context."
                                          binding = call.binding
                                          requiredChecks = Set.empty
                                          goal = false
                                          deadline = None }
                                    )
                                    |> ok

                                store.CompleteCall(
                                    contentLimits,
                                    attempt.id,
                                    CallOutcome.Returned(ToolOutput.Content(Some(body "pending child"))),
                                    now ()
                                )
                                |> ok
                                |> ignore

                                child)

                        let last = List.last children
                        let epoch = store.PresentationEpoch last |> ok |> Option.get
                        store.RecordPresentation(contentLimits, last, epoch, None) |> ok
                        let inputs = store.PendingInputs last |> ok

                        let _, finished =
                            store.ClaimTurn(
                                { request store directory parent with
                                    session = last
                                    binding = admission.binding
                                    tools = []
                                    conversation = Transcript.appendInputs [] inputs
                                    inputs = inputs |> List.map _.id },
                                "model-v1",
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
                                    | RuntimeEvent.SessionChanged session when not stop.IsCancellationRequested ->
                                        visited <- visited + 1
                                        visitedSessions <- Set.add session visitedSessions

                                        if visited = candidates.Length then
                                            pendingBeforeCleanup <- current.Value.HasPendingWork

                                            reportsBeforeCleanup <-
                                                store.PendingInputs parent.session
                                                |> ok
                                                |> List.filter (fun input -> input.kind = InputKind.Completion)
                                                |> List.length

                                            stop.Cancel()
                                    | _ -> () }

                        let execution = Execution(store, configuration)
                        current <- Some execution

                        try
                            execution.Run(stop.Token).GetAwaiter().GetResult()
                        with :? OperationCanceledException ->
                            ()

                        let reports () =
                            store.PendingInputs parent.session
                            |> ok
                            |> List.filter (fun input -> input.kind = InputKind.Completion)

                        Expect.equal visited candidates.Length "the test stops after one complete host round"
                        Expect.equal visitedSessions (Set.ofList candidates) "the round visits each candidate once"
                        Expect.equal reportsBeforeCleanup 0 "one round inspects the first 128 waiting children only"
                        Expect.equal (reports ()).Length 1 "Run cleanup advances the next bounded report batch"

                        Expect.isTrue
                            pendingBeforeCleanup
                            "the ready report beyond that batch keeps the host alive until cleanup"

                        execution.Step(parent.session, CancellationToken.None).GetAwaiter().GetResult()
                        |> ignore

                        Expect.equal (reports ()).Length 1 "a standalone step does not duplicate the drained report"
                        execution.RunUntilIdle(parent.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal (reports ()).Length 1 "standalone idle driving does not duplicate a report")
                testCase "result windows survive reopening and end at the deadline or new guidance"
                <| fun () ->
                    for newGuidance in [ false; true ] do
                        temporary (fun directory ->
                            let session =
                                use original = Store.openDirectory directory |> ok

                                let receipt =
                                    original.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                                let _, attempt =
                                    original.ClaimTurn(request original directory receipt, "model-v1", Instant 50L)
                                    |> ok

                                original.CommitTurn(
                                    contentLimits,
                                    attempt.id,
                                    response [ toolCall "waiting" ],
                                    (fun _ _ -> Ok("work-v1", ReplayPolicy.Repeatable, None)),
                                    Instant 100L
                                )
                                |> ok
                                |> ignore

                                receipt.session

                            use store = Store.openDirectory directory |> ok
                            let entered = gates ()

                            let pending =
                                TaskCompletionSource<CallOutcome<ToolOutput>>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let mutable elapsed = 1099L

                            let work =
                                tool ReplayPolicy.Repeatable (fun _ _ -> Ok None) (fun _ _ _ ->
                                    entered.TrySetResult() |> ignore
                                    pending.Task)

                            let configuration =
                                { settings [ work ] emptyModel with
                                    clock = fun () -> Instant elapsed }

                            let execution = Execution(store, configuration)

                            let pendingResults () =
                                store.PendingInputs session
                                |> ok
                                |> List.filter (fun input ->
                                    match input.kind with
                                    | InputKind.PendingResult _ -> true
                                    | _ -> false)

                            try
                                (pump execution session (fun () -> entered.Task.IsCompleted)).GetAwaiter().GetResult()
                                Expect.isEmpty (pendingResults ()) "reopening preserves the remaining result window"

                                if newGuidance then
                                    store.AdmitMessage(contentLimits, message directory "guidance" "Inspect this now")
                                    |> ok
                                    |> ignore
                                else
                                    elapsed <- 1100L

                                execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore

                                Expect.equal
                                    (pendingResults ()).Length
                                    1
                                    "deadline or useful input releases the native pending result"

                                store.PendingResults(
                                    contentLimits,
                                    session,
                                    Instant elapsed,
                                    configuration.resultWindow
                                )
                                |> ok

                                Expect.equal
                                    (pendingResults ()).Length
                                    1
                                    "repeated scheduling does not duplicate the result"

                                let history, _ = store.Conversation(session, contentLimits) |> ok

                                Expect.isTrue
                                    (Context.closed (
                                        Transcript.appendInputs history (store.PendingInputs session |> ok)
                                    ))
                                    "new input retains complete native tool pairing"
                            finally
                                pending.TrySetResult(CallOutcome.Returned(ToolOutput.Content None)) |> ignore
                                execution.Drain().GetAwaiter().GetResult())
                testCase "result window expires from durable model completion rather than later preparation"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                        let entered = gates ()

                        let pending =
                            TaskCompletionSource<CallOutcome<ToolOutput>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let (Instant origin) = now ()
                        let mutable elapsed = 750L

                        let model =
                            { emptyModel with
                                turn =
                                    fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response [ toolCall "waiting" ])) }

                        let work =
                            tool ReplayPolicy.Repeatable (fun _ _ -> Ok None) (fun _ _ _ ->
                                entered.TrySetResult() |> ignore
                                pending.Task)

                        let configuration =
                            { settings [ work ] model with
                                clock =
                                    fun () ->
                                        // Completion is stamped at origin. Any later clock read,
                                        // including a repeated finish, sees time already advanced.
                                        let completed =
                                            store.Attempts()
                                            |> ok
                                            |> List.exists (fun attempt ->
                                                attempt.completedAt.IsSome
                                                && attempt.request
                                                   |> Option.exists (fun request ->
                                                       request.purpose = ModelPurpose.Respond))

                                        Instant(origin + if completed then Volatile.Read(&elapsed) else 0L) }

                        let execution = Execution(store, configuration)

                        let pendingResults () =
                            store.PendingInputs receipt.session
                            |> ok
                            |> List.filter (fun input ->
                                match input.kind with
                                | InputKind.PendingResult _ -> true
                                | _ -> false)

                        try
                            (pump execution receipt.session (fun () -> entered.Task.IsCompleted))
                                .GetAwaiter()
                                .GetResult()

                            let modelAttempt =
                                store.Attempts() |> ok |> List.find (fun attempt -> attempt.request.IsSome)

                            Expect.equal
                                modelAttempt.completedAt
                                (Some(Instant origin))
                                "the model commit owns the timestamp"

                            Expect.isEmpty
                                (pendingResults ())
                                "preparation does not prematurely release pending results"

                            Volatile.Write(&elapsed, 999L)

                            execution.Step(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            Expect.isEmpty (pendingResults ()) "the complete result window is preserved"

                            Volatile.Write(&elapsed, 1000L)

                            execution.Step(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            Expect.equal
                                (pendingResults ()).Length
                                1
                                "pending delivery uses commit time, not a later clock"

                            execution.Step(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            Expect.equal
                                (pendingResults ()).Length
                                1
                                "expired windows do not duplicate the initial result"
                        finally
                            pending.TrySetResult(CallOutcome.Returned(ToolOutput.Content None)) |> ignore
                            execution.Drain().GetAwaiter().GetResult())
                testCase "complete reasoning takes precedence over streamed reasoning"
                <| fun () ->
                    for complete in [ None; Some "complete summary" ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let receipt =
                                store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                            let model =
                                { adapter = "model-v1"
                                  turn =
                                    fun context _ _ ->
                                        context.stream
                                            { session = context.session
                                              turn = context.callId
                                              attempt = context.attemptId
                                              reasoning = true
                                              text = "partial summary" }

                                        Task.FromResult(
                                            CallOutcome.Returned
                                                { response [] with
                                                    visibleReasoning = complete }
                                        ) }

                            Execution(store, settings [] model)
                                .RunUntilIdle(receipt.session, CancellationToken.None)
                                .GetAwaiter()
                                .GetResult()

                            let recorded =
                                store.Attempts()
                                |> ok
                                |> List.choose (fun attempt ->
                                    match attempt.outcome with
                                    | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                                        response.visibleReasoning
                                    | _ -> None)

                            Expect.equal
                                recorded
                                [ complete |> Option.defaultValue "partial summary" ]
                                "streamed reasoning fills only a missing complete summary")
                testCase "independent work overlaps while work sharing an exclusion key waits"
                <| fun () ->
                    for key in [ None; Some "resource" ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let session, _ =
                                prepare store directory [ toolCall "a"; toolCall "b" ] ReplayPolicy.AtMostOnce key

                            let release = gates ()
                            let mutable entered = 0

                            let adapter =
                                tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok key) (fun _ _ token ->
                                    task {
                                        Interlocked.Increment(&entered) |> ignore
                                        do! release.Task.WaitAsync token
                                        return CallOutcome.Returned(ToolOutput.Content(Some(body "done")))
                                    })

                            let configuration =
                                { settings [ adapter ] emptyModel with
                                    limits =
                                        { ExecutionLimits.defaults with
                                            maxRunningCalls = 2 } }

                            let execution = Execution(store, configuration)
                            let expected = if key.IsNone then 2 else 1

                            pump execution session (fun () -> Volatile.Read(&entered) >= expected)
                            |> fun task -> task.GetAwaiter().GetResult()

                            for _ in 1..3 do
                                execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore

                            Expect.equal
                                entered
                                expected
                                "the second shared-key action cannot enter before the first returns"

                            release.SetResult()
                            execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.equal entered 2 "both actions eventually execute")
                testCase "timed-out physical work and newly dispatched work share one capacity limit"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let oldSession, oldCalls =
                            prepare
                                store
                                directory
                                [ toolCall "a"; toolCall "b"; toolCall "c" ]
                                ReplayPolicy.AtMostOnce
                                None

                        let newSession, newCalls =
                            prepareSession
                                store
                                directory
                                "second"
                                [ toolCall "d"; toolCall "e"; toolCall "f"; toolCall "g" ]
                                ReplayPolicy.AtMostOnce
                                None

                        let oldPhysical =
                            TaskCompletionSource<CallOutcome<ToolOutput>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let newPhysical =
                            TaskCompletionSource<CallOutcome<ToolOutput>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        use dispatch = new ManualResetEventSlim(false)
                        let mutable newEntered = 0

                        let adapter =
                            tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun context _ _ ->
                                if context.session = oldSession then
                                    oldPhysical.Task
                                else
                                    // Adapter preparation can wait before it returns the physical Task.
                                    dispatch.Wait()
                                    Interlocked.Increment(&newEntered) |> ignore
                                    newPhysical.Task)

                        let configuration =
                            { settings [ adapter ] emptyModel with
                                attemptTimeout = TimeSpan.FromMilliseconds 50.0
                                limits =
                                    { ExecutionLimits.defaults with
                                        maxRunningCalls = 4
                                        maxAttempts = 1 } }

                        let execution = Execution(store, configuration)

                        try
                            pump execution oldSession (fun () ->
                                oldCalls |> List.forall (fun call -> store.CallState call.id |> ok = "blocked"))
                            |> fun task -> task.GetAwaiter().GetResult()

                            execution.Drain().GetAwaiter().GetResult()

                            execution.Step(newSession, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            let dispatched =
                                newCalls |> List.filter (fun call -> store.CallState call.id |> ok = "running")

                            Expect.equal
                                dispatched.Length
                                1
                                "three unfinished old tasks leave one slot even before the new adapter returns its Task"

                            dispatch.Set()

                            pump execution newSession (fun () -> Volatile.Read(&newEntered) = 1)
                            |> fun task -> task.GetAwaiter().GetResult()

                            oldPhysical.SetResult(CallOutcome.Returned(ToolOutput.Content None))
                            newPhysical.SetResult(CallOutcome.Returned(ToolOutput.Content None))
                            execution.RunUntilIdle(newSession, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.equal newEntered 4 "physical completion releases slots for every queued Call"
                        finally
                            dispatch.Set()

                            oldPhysical.TrySetResult(CallOutcome.Returned(ToolOutput.Content None))
                            |> ignore

                            newPhysical.TrySetResult(CallOutcome.Returned(ToolOutput.Content None))
                            |> ignore

                            execution.Drain().GetAwaiter().GetResult())
                testCase "a late physical failure is reported and a late ledger failure stops scheduling"
                <| fun () ->
                    for ledger in [ false; true ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let session, calls =
                                prepare store directory [ toolCall "a" ] ReplayPolicy.AtMostOnce None

                            let physical =
                                TaskCompletionSource<CallOutcome<ToolOutput>>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let problems = Collections.Concurrent.ConcurrentQueue<string>()

                            let configuration =
                                { settings
                                      [ tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ -> physical.Task) ]
                                      emptyModel with
                                    attemptTimeout = TimeSpan.FromMilliseconds 50.0
                                    notify =
                                        function
                                        | RuntimeEvent.Problem(_, text) -> problems.Enqueue text
                                        | _ -> ()
                                    limits =
                                        { ExecutionLimits.defaults with
                                            maxAttempts = 1 } }

                            let execution = Execution(store, configuration)

                            pump execution session (fun () -> store.CallState calls.Head.id |> ok = "blocked")
                            |> fun task -> task.GetAwaiter().GetResult()

                            physical.SetException(
                                if ledger then
                                    StoreFailure(IOException "ledger lost") :> exn
                                else
                                    IOException "disk vanished"
                            )

                            let step () =
                                execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore

                            if ledger then
                                Expect.throws step "a late ledger failure remains fatal"
                            else
                                step ()

                                Expect.isTrue
                                    (problems |> Seq.exists (fun text -> text.Contains "disk vanished"))
                                    "the late failure reaches the Session as evidence"

                            execution.Drain().GetAwaiter().GetResult())
                testCase "provider capacity includes timed-out physical turns across Sessions"
                <| fun () ->
                    temporary (fun directory ->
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
                            { adapter = "model-v1"
                              turn =
                                fun context _ _ ->
                                    Interlocked.Increment(&entered) |> ignore

                                    if context.session = first.session then
                                        physical.Task
                                    else
                                        Task.FromResult(CallOutcome.Returned(response [])) }

                        let configuration =
                            { settings [] model with
                                attemptTimeout = TimeSpan.FromMilliseconds 50.0
                                limits =
                                    { ExecutionLimits.defaults with
                                        maxRunningCalls = 4
                                        maxProviderTurns = 1
                                        maxAttempts = 1 } }

                        let execution = Execution(store, configuration)

                        try
                            pump execution first.session (fun () ->
                                store.Calls()
                                |> ok
                                |> List.exists (fun (call, state) ->
                                    call.session = first.session
                                    && call.target = CallTarget.Model
                                    && state = "blocked"))
                            |> fun task -> task.GetAwaiter().GetResult()

                            execution.Drain().GetAwaiter().GetResult()

                            execution.Step(second.session, CancellationToken.None).GetAwaiter().GetResult()
                            |> ignore

                            Expect.isEmpty
                                (store.Calls()
                                 |> ok
                                 |> List.filter (fun (call, _) -> call.session = second.session))
                                "a completed timeout does not free provider IO capacity"

                            Expect.equal (Volatile.Read(&entered)) 1 "the second provider has not been called"
                            physical.SetResult(CallOutcome.Returned(response []))
                            execution.RunUntilIdle(second.session, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.equal entered 2 "physical completion releases the provider slot"
                        finally
                            physical.TrySetResult(CallOutcome.Returned(response [])) |> ignore
                            execution.Drain().GetAwaiter().GetResult())
                testCase "model budget settles merged streamed and final usage"
                <| fun () ->
                    for input in [ 20L; 20_000L ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let receipt =
                                store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                            let model =
                                { adapter = "model-v1"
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

                            Execution(store, configuration)
                                .RunUntilIdle(receipt.session, CancellationToken.None)
                                .GetAwaiter()
                                .GetResult()

                            let completed = store.Attempts() |> ok |> List.exactlyOne
                            Expect.equal completed.usage.inputTokens (Some input) "streamed input usage is preserved"
                            Expect.equal completed.usage.outputTokens (Some 5L) "final output usage is preserved"

                            Expect.equal
                                (store.BudgetUsage receipt.session |> ok)
                                (input + 5L)
                                "the merged usage replaces the reservation whether below or above the estimate")
                testCase "new guidance reaches the next request while a slow tool remains pending"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, _ =
                            prepare store directory [ toolCall "slow" ] ReplayPolicy.AtMostOnce None

                        let entered = gates ()
                        let release = gates ()
                        let requests = Collections.Concurrent.ConcurrentQueue<TurnRequest>()

                        let adapter =
                            tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ token ->
                                task {
                                    entered.TrySetResult() |> ignore
                                    do! release.Task.WaitAsync token
                                    return CallOutcome.Returned(ToolOutput.Content(Some(body "completed later")))
                                })

                        let model =
                            { emptyModel with
                                turn =
                                    fun _ request _ ->
                                        requests.Enqueue request
                                        Task.FromResult(CallOutcome.Returned(response [])) }

                        let execution = Execution(store, settings [ adapter ] model)

                        pump execution session (fun () -> entered.Task.IsCompleted)
                        |> fun task -> task.GetAwaiter().GetResult()

                        store.AdmitMessage(contentLimits, message directory "during" "new guidance")
                        |> ok
                        |> ignore

                        pump execution session (fun () -> requests.Count = 1)
                        |> fun task -> task.GetAwaiter().GetResult()

                        let first = requests.ToArray().[0]

                        let taskItems =
                            first.conversation
                            |> List.filter (function
                                | TranscriptItem.Input({ origin = InputOrigin.Runtime "context" }, _) -> false
                                | _ -> true)

                        match taskItems with
                        | [ TranscriptItem.Input(_, original)
                            TranscriptItem.ToolCall call
                            TranscriptItem.ToolResult(id, pending)
                            TranscriptItem.Input(_, guidance) ] ->
                            Expect.equal (Content.preview original) "work" "the original request remains in history"

                            Expect.equal
                                id
                                call.providerCallId
                                "pending acknowledgment pairs with the original native call"

                            Expect.stringContains
                                (Content.preview pending)
                                "Pending Call"
                                "pending is not reported as completed"

                            Expect.equal
                                (Content.preview guidance)
                                "new guidance"
                                "guidance follows complete native pairs"
                        | _ -> failtestf "Unexpected transcript %A" first.conversation

                        release.SetResult()
                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal requests.Count 2 "a deferred completion wakes the conversation once"

                        let nativeResults =
                            requests.ToArray().[1].conversation
                            |> List.filter (function
                                | TranscriptItem.ToolResult _ -> true
                                | _ -> false)

                        Expect.equal
                            nativeResults.Length
                            1
                            "completion does not duplicate a provider tool-result identity") ]
          testList
              "integration"
              [ testCase "reply dispatch requires a child assignment"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let session, _ = prepare store directory [] ReplayPolicy.Repeatable None
                        let model, _ = store.Calls() |> ok |> List.exactlyOne

                        let invalid =
                            store.Transact(fun transaction ->
                                let call =
                                    { model with
                                        id = CallId.derive [ "invalid-root-reply" ] |> ok
                                        position = StoreRecords.nextPosition transaction
                                        parent = Some model.id
                                        target = CallTarget.Reply(body "reply", None)
                                        adapterFingerprint = "reply"
                                        replayPolicy = ReplayPolicy.Repeatable
                                        exclusionKey = Some("reply:" + SessionId.toText session) }

                                StoreRecords.appendCall transaction call
                                call)
                            |> ok

                        let execution = Execution(store, settings [] emptyModel)
                        let attempts = store.Attempts() |> ok
                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()

                        Expect.equal (store.CallState invalid.id |> ok) "blocked" "a root has no parent destination"
                        Expect.equal (store.Attempts() |> ok) attempts "invalid delivery cannot start or retry")

                testCase "changed per-call execution conditions block dispatch and reconciliation"
                <| fun () ->
                    for interrupted in [ false; true ] do
                        for change in [ "fingerprint"; "policy"; "key"; "exception" ] do
                            temporary (fun directory ->
                                use store = Store.openDirectory directory |> ok

                                let session, calls =
                                    prepare store directory [ toolCall "effect" ] ReplayPolicy.AtMostOnce None

                                if interrupted then
                                    store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok |> ignore

                                let adapter =
                                    { tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ ->
                                          failtest "A changed execution contract cannot execute") with
                                        bind =
                                            fun _ _ ->
                                                match change with
                                                | "fingerprint" -> Ok("changed", ReplayPolicy.AtMostOnce, None)
                                                | "policy" -> Ok("work-v1", ReplayPolicy.Repeatable, None)
                                                | "key" -> Ok("work-v1", ReplayPolicy.AtMostOnce, Some "new-resource")
                                                | _ -> invalidOp "Binding parser failed"
                                        reconcile = Some(fun _ _ _ -> failtest "A changed contract cannot reconcile") }

                                let execution = Execution(store, settings [ adapter ] emptyModel)
                                execution.Recover()

                                execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore

                                let _, state =
                                    store.Calls() |> ok |> List.find (fun (call, _) -> call.id = calls.Head.id)

                                Expect.equal state "blocked" "the recorded binding remains authoritative")
                testCase "unknown effects require reconciliation or sourced resolution"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "effect" ] ReplayPolicy.AtMostOnce None

                        let _, attempt = store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok

                        store.CompleteCall(
                            contentLimits,
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.create (body "effect may have happened")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        store.ReopenRepeatable(calls.Head.id, "work-v1") |> ok

                        Expect.equal
                            ((store.Calls() |> ok |> List.find (fun (call, _) -> call.id = calls.Head.id))
                             |> snd)
                            "blocked"
                            "at-most-once work is not blindly repeated"

                        let outsider =
                            { source with
                                principal = "another user" }

                        Expect.isError
                            (store.Resolve(
                                contentLimits,
                                calls.Head.id,
                                "resolve",
                                outsider,
                                BlockedCallResolution.Returned(ToolOutput.Content(Some(body "receipt"))),
                                now ()
                            ))
                            "unrelated principal cannot invent evidence"

                        let receipt =
                            store.Resolve(
                                contentLimits,
                                calls.Head.id,
                                "resolve",
                                source,
                                BlockedCallResolution.Returned(ToolOutput.Content(Some(body "external receipt #42"))),
                                now ()
                            )
                            |> ok

                        let duplicate =
                            store.Resolve(
                                contentLimits,
                                calls.Head.id,
                                "resolve",
                                source,
                                BlockedCallResolution.Returned(ToolOutput.Content(Some(body "external receipt #42"))),
                                now ()
                            )
                            |> ok

                        Expect.equal receipt.position duplicate.position "resolution redelivery is idempotent"

                        let results =
                            store.PendingInputs session
                            |> ok
                            |> List.filter (fun input -> input.kind = InputKind.Completion)

                        Expect.equal results.Length 1 "exactly one later completion follows the unknown result"

                        Expect.equal
                            (Content.preview results.Head.content)
                            "external receipt #42"
                            "resolution preserves the evidence"

                        Expect.equal
                            ((store.Attempts() |> ok |> List.last).kind)
                            AttemptKind.Reconcile
                            "evidence is recorded as reconciliation")
                testCase "recovery checks an external effect without executing it again"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "effect" ] ReplayPolicy.AtMostOnce None

                        store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok |> ignore
                        let mutable reconciliations = 0

                        let adapter =
                            { tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ ->
                                  failtest "External action must not run again") with
                                reconcile =
                                    Some(fun context _ _ ->
                                        Expect.equal
                                            context.kind
                                            AttemptKind.Reconcile
                                            "adapter knows it is checking evidence"

                                        reconciliations <- reconciliations + 1

                                        Task.FromResult(
                                            CallOutcome.Returned(ToolOutput.Content(Some(body "confirmed effect")))
                                        )) }

                        let execution = Execution(store, settings [ adapter ] emptyModel)
                        execution.Recover()
                        execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal reconciliations 1 "one reconciliation establishes the result"

                        Expect.isTrue
                            (store.Calls() |> ok |> List.forall (fun (_, state) -> state = "settled"))
                            "reconciled work settles")
                testCase "interrupted reconciliation can resume but inconclusive evidence cannot loop"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let _, calls =
                            prepare store directory [ toolCall "effect" ] ReplayPolicy.AtMostOnce None

                        store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok |> ignore
                        store.AbandonRunning(contentLimits, now ()) |> ok
                        store.ClaimReconciliation(calls.Head.id, "work-v1", now ()) |> ok |> ignore
                        store.AbandonRunning(contentLimits, now ()) |> ok
                        let _, attempt = store.ClaimReconciliation(calls.Head.id, "work-v1", now ()) |> ok

                        store.CompleteCall(
                            contentLimits,
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.create (body "external evidence is still unknown")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.isError
                            (store.ClaimReconciliation(calls.Head.id, "work-v1", now ()))
                            "an actual unknown result requires new evidence")
                testCase "reconciliation waiting for evidence does not keep the host alive"
                <| fun () ->
                    for exhausted in [ false; true ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let session, calls =
                                prepare store directory [ toolCall "effect" ] ReplayPolicy.AtMostOnce None

                            let mutable reconciliations = 0

                            let adapter =
                                { tool ReplayPolicy.AtMostOnce (fun _ _ -> Ok None) (fun _ _ _ ->
                                      failtest "External action must not run again") with
                                    reconcile =
                                        Some(fun _ _ _ ->
                                            reconciliations <- reconciliations + 1

                                            Task.FromResult(
                                                CallOutcome.Indeterminate(
                                                    Problem.create (body "Evidence is unknown.")
                                                )
                                            )) }

                            let configuration =
                                { settings [ adapter ] emptyModel with
                                    limits =
                                        { ExecutionLimits.defaults with
                                            maxAttempts = 2 } }

                            let execution = Execution(store, configuration)
                            store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok |> ignore
                            execution.Recover()

                            if exhausted then
                                for _ in 1 .. configuration.limits.maxAttempts do
                                    store.ClaimReconciliation(calls.Head.id, "work-v1", now ()) |> ok |> ignore
                                    store.AbandonRunning(contentLimits, now ()) |> ok
                            else
                                Expect.isTrue execution.HasPendingWork "the first observation can still progress"

                            execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()

                            Expect.equal
                                reconciliations
                                (if exhausted then 0 else 1)
                                "only observations with remaining evidence work reach the adapter"

                            Expect.isEmpty (store.ReconciliationCalls() |> ok) "new evidence is required"
                            Expect.isFalse execution.IsBusy "ordinary result delivery has finished"
                            Expect.isFalse execution.HasPendingWork "waiting for evidence allows idle exit"

                            let attempts = store.Attempts() |> ok
                            execution.Recover()

                            for _ in 1..3 do
                                execution.Step(session, CancellationToken.None).GetAwaiter().GetResult()
                                |> ignore

                            Expect.equal (store.Attempts() |> ok) attempts "scans and recovery cannot retry the action"
                            Expect.isFalse execution.HasPendingWork "recovery does not revive exhausted observations"

                            Expect.isError
                                (store.ClaimReconciliation(calls.Head.id, "work-v1", now ()))
                                "direct claims enforce the same evidence boundary")
                testCase "cancelled reads do not reopen into an undispatchable queue on restart"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "read" ] ReplayPolicy.Repeatable None

                        store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok |> ignore

                        store.ApplyControl(contentLimits, session, "cancel", source, SessionControl.Cancel, now ())
                        |> ok
                        |> ignore

                        store.AbandonRunning(contentLimits, now ()) |> ok
                        store.ReopenRepeatable(calls.Head.id, "work-v1") |> ok

                        Expect.equal
                            (store.CallState calls.Head.id |> ok)
                            "blocked"
                            "uncertainty is retained without restarting cancelled work")
                testCase "a late unknown read result cannot schedule another execution after cancellation"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "read" ] ReplayPolicy.Repeatable None

                        let _, attempt = store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok

                        store.ApplyControl(contentLimits, session, "cancel", source, SessionControl.Cancel, now ())
                        |> ok
                        |> ignore

                        let outcome = CallOutcome.Indeterminate(Problem.create (body "late unknown result"))
                        store.CompleteCall(contentLimits, attempt.id, outcome, now ()) |> ok |> ignore

                        Expect.equal
                            (store.CallState calls.Head.id |> ok)
                            "blocked"
                            "unknown effect remains inspectable without a queued retry"

                        Expect.isEmpty
                            (store.EligibleCalls(session, now ()) |> ok)
                            "cancelled read cannot dispatch again")
                testCase "cancel preserves native pairs without waking old work or losing results to a cancelled turn"
                <| fun () ->
                    for phase in [ "queued"; "running"; "in-flight-result" ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

                            let session, calls =
                                prepare store directory [ toolCall "native" ] ReplayPolicy.Repeatable None

                            let work =
                                if phase = "queued" then
                                    None
                                else
                                    Some(store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok |> snd)

                            let mutable reading = None

                            if phase = "in-flight-result" then
                                store.CompleteCall(
                                    contentLimits,
                                    work.Value.id,
                                    CallOutcome.Returned(ToolOutput.Content(Some(body "observed result"))),
                                    now ()
                                )
                                |> ok
                                |> ignore

                                let history, envelopes = store.Conversation(session, contentLimits) |> ok
                                let inputs = store.PendingInputs session |> ok

                                let request =
                                    { session = session
                                      purpose = ModelPurpose.Respond
                                      binding = binding directory
                                      prefix = body "instructions"
                                      prefixDigest = "prefix"
                                      tools = [ declaration ]
                                      conversation = Transcript.appendInputs history inputs
                                      envelopes = envelopes
                                      inputs = inputs |> List.map _.id }

                                reading <- Some(store.ClaimTurn(request, "model-v1", now ()) |> ok |> snd)

                            store.ApplyControl(contentLimits, session, "cancel", source, SessionControl.Cancel, now ())
                            |> ok
                            |> ignore

                            if phase = "running" then
                                store.CompleteCall(
                                    contentLimits,
                                    work.Value.id,
                                    CallOutcome.Returned(ToolOutput.Content(Some(body "late result"))),
                                    now ()
                                )
                                |> ok
                                |> ignore

                            reading
                            |> Option.iter (fun attempt ->
                                store.CommitTurn(
                                    contentLimits,
                                    attempt.id,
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
                                { adapter = "model-v1"
                                  turn =
                                    fun _ request _ ->
                                        turns <- turns + 1

                                        Expect.isTrue
                                            (Context.closed request.conversation)
                                            "new guidance has complete native pairs"

                                        Task.FromResult(CallOutcome.Returned(response [])) }

                            let execution = Execution(store, settings [] model)
                            execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.equal turns 0 "cancellation never resumes old work"

                            store.AdmitMessage(contentLimits, message directory "new" "new task")
                            |> ok
                            |> ignore

                            execution.RunUntilIdle(session, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.equal turns 1 "new guidance can safely start another turn")
                testCase "resolving a failed model Call preserves native results for its continuation"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let session, calls =
                            prepare store directory [ toolCall "native" ] ReplayPolicy.Repeatable None

                        let _, work = store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok

                        store.CompleteCall(
                            contentLimits,
                            work.id,
                            CallOutcome.Returned(ToolOutput.Content(Some(body "observed"))),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let history, envelopes = store.Conversation(session, contentLimits) |> ok
                        let inputs = store.PendingInputs session |> ok

                        let request =
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = binding directory
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = [ declaration ]
                              conversation = Transcript.appendInputs history inputs
                              envelopes = envelopes
                              inputs = inputs |> List.map _.id }

                        let call, attempt = store.ClaimTurn(request, "model-v1", now ()) |> ok

                        store.FailTurn(
                            attempt.id,
                            CallOutcome.Failed(Problem.create (body "invalid response")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        store.Resolve(
                            contentLimits,
                            call.id,
                            "resolve",
                            source,
                            BlockedCallResolution.Failed(
                                Problem.create (body "Confirmed failure; report the observed result.")
                            ),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let mutable turns = 0

                        let model =
                            { adapter = "model-v1"
                              turn =
                                fun _ request _ ->
                                    turns <- turns + 1

                                    Expect.isTrue
                                        (Context.closed request.conversation)
                                        "resolution cannot consume an uncommitted native pair"

                                    Task.FromResult(CallOutcome.Returned(response [])) }

                        Execution(store, settings [] model)
                            .RunUntilIdle(session, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()

                        Expect.equal
                            turns
                            1
                            "resolution schedules a fresh continuation without reusing the settled Call")
                testCase "cancelled model output retains usage and cannot create actions"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(contentLimits, message directory "first" "work") |> ok

                        let call, attempt =
                            store.ClaimTurn(request store directory receipt, "model-v1", now ()) |> ok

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
                                attempt.id,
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

                        Expect.equal
                            controls.outputRepairs
                            0
                            "cancelled response cannot charge the next task's repair cap"

                        Expect.equal
                            (store.Calls() |> ok)
                            [ call, "settled" ]
                            "cancelled model is settled rather than blocked"

                        Expect.equal (store.BudgetUsage receipt.session |> ok) 15L "known usage remains charged"

                        Expect.equal
                            (store.SessionState receipt.session |> ok)
                            "idle"
                            "control notices alone do not make new task work"

                        let history, _ = store.Conversation(receipt.session, contentLimits) |> ok
                        Expect.isEmpty history "cancelled output cannot leave an unpaired native tool call"

                        store.AdmitMessage(contentLimits, message directory "later" "new task")
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.SessionState receipt.session |> ok)
                            "runnable"
                            "a later message can start fresh work")
                testCase "budget reservations are atomic and missing usage remains charged"
                <| fun () ->
                    temporary (fun directory ->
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
                            (store.ClaimTurn(request store directory receipt, "model-v1", now ()))
                            "insufficient budget prevents provider IO"

                        Expect.equal
                            (store.ClaimTurnForDispatch(request store directory receipt, "model-v1", now ()))
                            (Error DispatchError.BudgetInsufficient)
                            "the scheduler receives the budget precondition without parsing its message"

                        Expect.isEmpty (store.Attempts() |> ok) "failed reservation leaves no running attempt"

                        Execution(store, settings [] emptyModel)
                            .RunUntilIdle(receipt.session, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()

                        let paused = store.Controls receipt.session |> ok
                        Expect.isTrue paused.budgetPaused "the typed budget precondition pauses provider scheduling"
                        Expect.isFalse paused.paused "budget exhaustion does not pause context composition"
                        Expect.isEmpty (store.Attempts() |> ok) "a scheduler reservation failure also rolls back"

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

                        let call, attempt =
                            store.ClaimTurn(request store directory receipt, "model-v1", now ()) |> ok

                        let reserved = store.BudgetUsage receipt.session |> ok
                        Expect.isGreaterThan reserved 8192L "reservation includes prompt and output allowance"

                        store.FailTurn(
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.create (body "connection lost")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.BudgetUsage receipt.session |> ok)
                            reserved
                            "unknown usage retains the reservation"

                        let retried, retry = store.ClaimCall(contentLimits, call.id, now ()) |> ok
                        Expect.equal retried.id call.id "retry keeps its Call identity"
                        Expect.equal retry.number 2L "retry gets another Attempt"

                        Expect.equal
                            (store.BudgetUsage receipt.session |> ok)
                            (2L * reserved)
                            "a retry reserves additional capacity")
                testCase "recovery replays only matching repeatable work"
                <| fun () ->
                    temporary (fun directory ->
                        let store = Store.openDirectory directory |> ok

                        let _, calls =
                            prepare store directory [ toolCall "repeat"; toolCall "once" ] ReplayPolicy.Repeatable None

                        store.ClaimCall(contentLimits, calls[0].id, now ()) |> ok |> ignore
                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory directory |> ok
                        reopened.AbandonRunning(contentLimits, now ()) |> ok
                        reopened.ReopenRepeatable(calls[0].id, "different") |> ok

                        Expect.equal
                            ((reopened.Calls() |> ok |> List.find (fun (call, _) -> call.id = calls[0].id))
                             |> snd)
                            "blocked"
                            "changed meaning cannot be retried"

                        reopened.ReopenRepeatable(calls[0].id, "work-v1") |> ok
                        let _, retry = reopened.ClaimCall(contentLimits, calls[0].id, now ()) |> ok
                        Expect.equal retry.number 2L "recovery records a new execution attempt") ] ]
