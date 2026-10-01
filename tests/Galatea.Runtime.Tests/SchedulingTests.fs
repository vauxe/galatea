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
      reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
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

    let _, calls =
        store.CommitTurn(contentLimits, attempt.id, response items, (fun _ _ -> Ok("work-v1", policy, key)), now ())
        |> ok

    receipt.session, calls

let private prepare store directory items policy key =
    prepareSession store directory "main" items policy key

let tests =
    testList
        "scheduling"
        [ testList
              "e2e"
              [ testCase "host liveness includes queued work and future retries but excludes paused work"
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
                                          Task.FromResult(CallOutcome.Returned None)) ]
                                    emptyModel
                            )

                        Expect.isTrue execution.HasPendingWork "admitted tool can run without another client"

                        let _, attempt = store.ClaimCall(contentLimits, calls.Head.id, now ()) |> ok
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

                        store.ApplyControl(contentLimits, session, "pause", source, SessionControl.Pause, now ())
                        |> ok
                        |> ignore

                        Expect.isFalse execution.HasPendingWork "paused retry cannot advance")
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

                            let started =
                                execution.Step(receipt.session, CancellationToken.None).GetAwaiter().GetResult()

                            let controls = store.Controls receipt.session |> ok
                            Expect.isFalse started "an ordinary failure does not request stale-context recomposition"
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

                        let _, calls =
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
                                    CallOutcome.Returned(Some(body "pending child")),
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

                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 3.0)
                        let mutable visited = 0

                        let configuration =
                            { settings [] emptyModel with
                                limits = configuredLimits
                                notify =
                                    function
                                    | RuntimeEvent.SessionChanged _ ->
                                        visited <- visited + 1

                                        if visited = sessions.Length then
                                            stop.Cancel()
                                    | _ -> () }

                        let execution = Execution(store, configuration)

                        try
                            execution.Run(stop.Token).GetAwaiter().GetResult()
                        with :? OperationCanceledException ->
                            ()

                        let reports () =
                            store.PendingInputs parent.session
                            |> ok
                            |> List.filter (fun input -> input.kind = InputKind.Completion)

                        Expect.equal visited sessions.Length "the test stops after one complete host round"
                        Expect.isEmpty (reports ()) "one round inspects the first 128 waiting children only"

                        Expect.isTrue
                            execution.HasPendingWork
                            "the ready report beyond that batch keeps the host alive"

                        execution.Step(parent.session, CancellationToken.None).GetAwaiter().GetResult()
                        |> ignore

                        Expect.equal (reports ()).Length 1 "a standalone step advances the next global batch"
                        execution.RunUntilIdle(parent.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal (reports ()).Length 1 "standalone idle driving does not duplicate a report")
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
                                        return CallOutcome.Returned(Some(body "done"))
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

                            oldPhysical.SetResult(CallOutcome.Returned None)
                            newPhysical.SetResult(CallOutcome.Returned None)
                            execution.RunUntilIdle(newSession, CancellationToken.None).GetAwaiter().GetResult()
                            Expect.equal newEntered 4 "physical completion releases slots for every queued Call"
                        finally
                            dispatch.Set()
                            oldPhysical.TrySetResult(CallOutcome.Returned None) |> ignore
                            newPhysical.TrySetResult(CallOutcome.Returned None) |> ignore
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
                                    return CallOutcome.Returned(Some(body "completed later"))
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
              [ testCase "changed per-call execution conditions block dispatch and reconciliation"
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
                                BlockedCallResolution.Returned(Some(body "receipt")),
                                now ()
                            ))
                            "unrelated principal cannot invent evidence"

                        let receipt =
                            store.Resolve(
                                contentLimits,
                                calls.Head.id,
                                "resolve",
                                source,
                                BlockedCallResolution.Returned(Some(body "external receipt #42")),
                                now ()
                            )
                            |> ok

                        let duplicate =
                            store.Resolve(
                                contentLimits,
                                calls.Head.id,
                                "resolve",
                                source,
                                BlockedCallResolution.Returned(Some(body "external receipt #42")),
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
                                        Task.FromResult(CallOutcome.Returned(Some(body "confirmed effect")))) }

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
                                    CallOutcome.Returned(Some(body "observed result")),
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
                                    CallOutcome.Returned(Some(body "late result")),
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

                        store.CompleteCall(contentLimits, work.id, CallOutcome.Returned(Some(body "observed")), now ())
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

                        let completed, children =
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
                            .Step(receipt.session, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()
                        |> ignore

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
