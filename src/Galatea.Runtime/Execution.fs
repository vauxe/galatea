namespace Galatea.Runtime

open System
open System.Text
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open System.Collections.Generic
open Galatea.Core

type ModelAdapter =
    { turn: OperationContext -> TurnRequest -> CancellationToken -> Task<CallOutcome<TurnResponse>> }

type ToolAdapter =
    { declaration: ToolDeclaration
      isAvailable: Session -> bool
      resources: CallId -> ToolRequest -> Result<CallResources, string>
      execute: OperationContext -> ToolRequest -> CancellationToken -> Task<CallOutcome<ToolOutput>> }

type ToolPublicationPolicy =
    { alwaysOffered: Set<string>
      discoveryTool: string option }

module ToolPublicationPolicy =
    [<Literal>]
    let maximumTools = 32

    [<Literal>]
    let maximumBytes = 65_536L

    let byteSize (declarations: ToolDeclaration list) =
        declarations
        |> List.sumBy (fun tool ->
            ExactText.utf8ByteLength tool.inputSchema
            + int64 (Utf8.byteCount tool.description))

    let empty =
        { alwaysOffered = Set.empty
          discoveryTool = None }

module ToolAdapter =
    let writable (binding: SessionBinding) = not binding.writeScope.IsEmpty

    let available (session: Session) (adapter: ToolAdapter) =
        let binding = session.binding

        (adapter.declaration.name = GoalTool.toolName
         || Set.contains adapter.declaration.name binding.tools)
        && adapter.isAvailable session

    let offered policy hasGoal selection (session: Session) (adapters: ToolAdapter list) =
        let declarations =
            adapters
            |> List.filter (fun tool -> available session tool)
            |> List.map _.declaration
            |> fun declarations ->
                if hasGoal then
                    GoalTool.declaration :: declarations
                else
                    declarations

        let mandatory name =
            name = GoalTool.toolName
            || Set.contains name policy.alwaysOffered
            || policy.discoveryTool = Some name

        match selection with
        | Some selected ->
            declarations
            |> List.filter (fun tool -> mandatory tool.name || List.contains tool.contractKey selected)
        | None when
            declarations.Length > ToolPublicationPolicy.maximumTools
            || ToolPublicationPolicy.byteSize declarations > ToolPublicationPolicy.maximumBytes
            ->
            if declarations |> List.exists (fun tool -> policy.discoveryTool = Some tool.name) then
                declarations |> List.filter (fun tool -> mandatory tool.name)
            else
                invalidOp "This tool catalog requires a discovery adapter."
        | None -> declarations

    let resources id call adapter =
        try
            adapter.resources id call
        with
        | :? StoreFailure -> reraise ()
        | failure -> Error("Tool resource could not be determined: " + failure.Message)

[<RequireQualifiedAccess>]
type RuntimeEvent =
    | SessionChanged of SessionId
    | CallChanged of Call * CallObservation option * CallState
    | Reply of Call * CallObservation * AgentContent list
    | Notice of Input
    | Delta of TextDelta
    | Problem of SessionId * string
    | HistoryLimit of RetentionReport option

type ExecutionSettings =
    { context: ContextPolicy
      contentLimits: ContentLimits
      model: SessionBinding -> ModelAdapter
      tools: ToolAdapter list
      toolPublication: ToolPublicationPolicy
      prefix: Session -> AgentContent
      notify: RuntimeEvent -> unit
      clock: unit -> Instant
      operationTimeout: TimeSpan
      inlineResultBytes: int64
      limits: ExecutionLimits }

module Content =
    let text limits value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.bind (fun text -> Ok(ContentPart.Text text))
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun part -> AgentContent.tryCreate limits [ part ] |> Result.mapError (sprintf "%A"))

    // Adapter results are bounded after execution, without changing the outcome.
    let result parts =
        AgentContent.tryCreate
            { maxParts = Int32.MaxValue
              maxInlineUtf8Bytes = Int64.MaxValue
              maxReferencedBytes = Int64.MaxValue
              maxPreviewUtf8Bytes = Int64.MaxValue }
            parts
        |> Database.require

    let resultText value =
        ExactText.tryCreate Int64.MaxValue value
        |> Database.require
        |> ContentPart.Text
        |> List.singleton
        |> result

    let preview content =
        AgentContent.parts content
        |> List.map (function
            | ContentPart.Text text -> ExactText.value text
            | ContentPart.Media reference
            | ContentPart.Reference reference ->
                let preview =
                    ExactContentRef.preview reference
                    |> Option.map ExactText.value
                    |> Option.defaultValue ""

                $"[content sha256:%s{ContentDigest.toText (ExactContentRef.digest reference)}; %d{ExactContentRef.byteLength reference} bytes; %s{ExactContentRef.mediaType reference}]\n%s{preview}")
        |> String.concat "\n"

/// Keeps the exact UTF-16 prefix while excluding a surrogate cut by the cap.
type internal VisibleReasoningCapture(maximumChars: int) =
    let value = StringBuilder()

    member _.Append(text: string) =
        let count = min text.Length (maximumChars - value.Length)

        if count > 0 then
            value.Append(text, 0, count) |> ignore

    member _.Snapshot() =
        let count = value.Length

        if count > 0 && Char.IsHighSurrogate value[count - 1] then
            value.ToString(0, count - 1)
        else
            value.ToString()

type private PreparationKey =
    { binding: SessionBinding
      epoch: string option
      cancelPosition: int64 }

type private RequestPreparation =
    { key: PreparationKey
      work: Task<Result<AgentContent, DispatchError>> }

type private PreparedEstimate = { key: PreparationKey; tokens: int64 }

type private OperationResult =
    | ModelResult of CallOutcome<TurnResponse> * Task option
    | ToolResult of CallOutcome<ToolOutput> * Task option

/// The outcome of preparing a new model request for a Session.
type private TurnStep =
    | Idle of progressed: bool
    | Ready of TurnRequest * cancelPosition: int64
    | Failed of DispatchError

type private CommittedResult =
    { observation: CallObservation
      admitted: Call list
      replies: AgentContent list }

/// Cancellation callbacks must not block the scheduler or the host signal handler.
type private OperationCancellation(parent: CancellationToken) =
    let source = new CancellationTokenSource()
    let cancellation = lazy (source.CancelAsync())
    let registration = parent.Register(fun () -> cancellation.Value |> ignore)

    member _.Token = source.Token
    member _.IsCancellationRequested = source.IsCancellationRequested
    member _.Cancel() = cancellation.Value

    member _.Pending =
        if cancellation.IsValueCreated then
            Some cancellation.Value
        else
            None

    member this.Release() =
        registration.Dispose()

        match this.Pending with
        | Some pending when not pending.IsCompleted ->
            pending.ContinueWith(
                (fun (completed: Task) ->
                    completed.Exception |> ignore
                    source.Dispose()),
                TaskScheduler.Default
            )
            |> ignore
        | _ -> source.Dispose()

type private RunningOperation =
    { call: Call
      observation: CallObservation
      cancellation: OperationCancellation
      work: Task<OperationResult>
      mutable committed: CommittedResult option }

type private ChildCleanup =
    { response: CallId option
      cancellation: OperationCancellation
      work: Task<Result<unit, string>> }

type Execution
    (
        store: Store,
        settings: ExecutionSettings,
        ?historyBytes: int64,
        ?shutdownTimeout: TimeSpan,
        ?closeChild: SessionId -> CancellationToken -> Task<Result<unit, string>>
    ) =
    let require =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    let shutdownTimeout = defaultArg shutdownTimeout (TimeSpan.FromSeconds 5.)
    let callbacks = obj ()
    let mutable callbacksOpen = true
    let mutable closed = false
    let mutable schedulerOwner = 0
    let mutable completionNeedsScan = false
    let mutable lastAdmission: SessionId option = None
    let mutable admittedInRound = false
    let preparations = ConcurrentDictionary<SessionId, RequestPreparation>()
    let estimates = ConcurrentDictionary<SessionId, PreparedEstimate>()
    let running = ConcurrentDictionary<CallId, RunningOperation>()
    let physical = ConcurrentDictionary<CallId, Call * Task>()
    let childCleanups = ConcurrentDictionary<SessionId, ChildCleanup>()
    let closedChildResources = ConcurrentDictionary<SessionId, CallId option>()
    let dispatchProblems = Dictionary<SessionId, string>()
    // Scheduler-owned response cycles. Only their identity crosses asynchronous adapter calls.
    let executions = Dictionary<SessionId, int64 * CallId>()
    let pulse = new SemaphoreSlim(0, 1)
    let mutable retentionAt = settings.clock ()
    let mutable historyLimit: RetentionReport option = None

    let ownScheduler () =
        if Volatile.Read(&closed) then
            invalidOp "Execution has shut down. Create a new host and resume explicitly."

        if Interlocked.CompareExchange(&schedulerOwner, 1, 0) <> 0 then
            invalidOp "Execution already has an active scheduler owner."

        { new IDisposable with
            member _.Dispose() = Volatile.Write(&schedulerOwner, 0) }

    let wake () =
        try
            pulse.Release() |> ignore
        with :? SemaphoreFullException ->
            ()

    let goalTool =
        { declaration = GoalTool.declaration
          isAvailable = fun _ -> true
          resources = fun _ _ -> Ok(CallResources.execution None)

          execute =
            fun _ _ _ ->
                Task.FromResult(
                    CallOutcome.Returned(
                        ToolOutput.Content(
                            Some(Content.text settings.contentLimits "Goal decision received." |> require)
                        )
                    )
                ) }

    let adapters = goalTool :: settings.tools

    let tools =
        adapters |> List.map (fun tool -> tool.declaration.name, tool) |> Map.ofList

    let modelFor (request: TurnRequest) = settings.model request.binding

    do
        store.Configure settings.limits

        if historyBytes |> Option.exists (fun maximum -> maximum < 0L) then
            invalidArg "historyBytes" "The history payload budget must be nonnegative."

        if tools.Count <> adapters.Length then
            invalidArg "settings" "Duplicate tool names."

        if
            settings.context.windowTokens <= settings.limits.maxOutputTokens
            || settings.context.thresholdTokens <= 0L
            || settings.context.thresholdTokens > settings.context.windowTokens - settings.limits.maxOutputTokens
            || settings.context.summaryBytes <= 0L
        then
            invalidArg "settings" "Context limits are invalid."

        if shutdownTimeout <= TimeSpan.Zero || shutdownTimeout > TimeSpan.FromMinutes 1. then
            invalidArg "shutdownTimeout" "Shutdown cleanup must be positive and at most one minute."

        if settings.operationTimeout <= TimeSpan.Zero then
            invalidArg "settings" "CallObservation timeout must be positive."

    let problem value =
        let body =
            match Content.text settings.contentLimits value with
            | Ok body -> body
            | Error _ -> Content.text settings.contentLimits "" |> require

        Problem.create body

    let notify value =
        try
            settings.notify value
        with
        | :? StoreFailure -> reraise ()
        | _ -> ()

    let canCloseChild session response =
        closeChild.IsNone
        || match closedChildResources.TryGetValue session with
           | true, approved -> approved = response
           | _ -> false

    let finishChildCleanup session (pending: ChildCleanup) outcome =
        match outcome with
        | Ok() -> closedChildResources[session] <- pending.response
        | Error reason ->
            store.SuspendChildCleanup(settings.contentLimits, session, pending.response, reason)
            |> require
            |> Option.iter (RuntimeEvent.Notice >> notify)

        // Keep script drain busy until this cleanup result has been scanned for child report delivery.
        Volatile.Write(&completionNeedsScan, true)
        childCleanups.TryRemove session |> ignore
        pending.cancellation.Release()
        notify (RuntimeEvent.SessionChanged session)

    let maintainChildCleanup cancellation =
        match closeChild with
        | None -> ()
        | Some cleanup ->
            for pair in childCleanups.ToArray() do
                if pair.Value.work.IsCompleted then
                    finishChildCleanup pair.Key pair.Value (pair.Value.work.GetAwaiter().GetResult())

            for session, response in store.ChildClosures() |> require do
                if not (canCloseChild session response) && not (childCleanups.ContainsKey session) then
                    closedChildResources.TryRemove session |> ignore
                    let stop = OperationCancellation(cancellation)

                    let work: Task<Result<unit, string>> =
                        Task.Run<Result<unit, string>>(fun () ->
                            task {
                                try
                                    return! cleanup session stop.Token
                                with
                                | :? StoreFailure as failure -> return raise failure
                                | failure -> return Error failure.Message
                            })

                    childCleanups[session] <-
                        { response = response
                          cancellation = stop
                          work = work }

                    work.ContinueWith((fun (_: Task<_>) -> wake ()), TaskScheduler.Default)
                    |> ignore

            for session in closedChildResources.Keys do
                if (store.Controls session |> require).ended then
                    closedChildResources.TryRemove session |> ignore

    let toolResources id (call: ToolRequest) =
        match Map.tryFind call.name tools with
        | None -> Error "Tool adapter is unavailable."
        | Some adapter -> ToolAdapter.resources id call adapter

    let executionFor (call: Call) cancelPosition =
        match executions.TryGetValue call.session with
        | true, (generation, id) when generation = cancelPosition -> id
        | _ ->
            executions[call.session] <- cancelPosition, call.id
            call.id

    let context executionId (call: Call) (observation: CallObservation) emit =
        let (Instant now) = settings.clock ()

        { session = call.session
          binding = observation.request |> Option.map _.binding |> Option.defaultValue call.binding
          callId = call.id
          executionId = executionId
          deadline = Instant(now + int64 settings.operationTimeout.TotalMilliseconds)
          observeUsage =
            fun usage ->
                lock callbacks (fun () ->
                    if callbacksOpen then
                        store.ObserveUsage(observation.id, usage) |> require)
          stream =
            fun delta ->
                if
                    Volatile.Read(&callbacksOpen)
                    && delta.session = call.session
                    && delta.turn = call.id
                then
                    emit delta }

    let executeWithDeadline
        (context: OperationContext)
        cancellation
        (invoke: CancellationToken -> Task<CallOutcome<'a>>)
        =
        task {
            let mutable physicalWork = None

            use timeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

            let (Instant due) = context.deadline
            let (Instant now) = settings.clock ()

            if now >= due || timeout.IsCancellationRequested then
                let reason =
                    problem "Execution was cancelled or its deadline expired before dispatch."

                return CallOutcome.Refused reason, None
            else
                timeout.CancelAfter(TimeSpan.FromMilliseconds(float (due - now)))

                try
                    let pending = invoke timeout.Token
                    physicalWork <- Some(pending :> Task)
                    let! outcome = pending.WaitAsync timeout.Token
                    return outcome, physicalWork
                with
                | :? StoreFailure as failure -> return raise failure
                | failure -> return CallOutcome.Indeterminate(problem failure.Message), physicalWork
        }

    let executeTool executionId (call: Call) (observation: CallObservation) cancellation =
        let context = context executionId call observation ignore

        executeWithDeadline context cancellation (fun token ->
            match call.target with
            | CallTarget.Tool(tool, _) ->
                match Map.tryFind tool.name tools with
                | Some adapter ->
                    let current =
                        store.Session call.session
                        |> require
                        |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                    if
                        not (
                            ToolAdapter.available current adapter
                            && ToolAdapter.available { current with binding = call.binding } adapter
                        )
                    then
                        Task.FromResult(CallOutcome.Refused(problem "Session no longer grants this tool."))
                    else
                        adapter.execute context tool token
                | _ -> Task.FromResult(CallOutcome.Refused(problem "The requested tool is no longer available."))
            | _ -> invalidOp "Only tool Calls use external tool execution.")

    let executeModel executionId (call: Call) (observation: CallObservation) (request: TurnRequest) cancellation =
        task {
            let streamGate = obj ()
            let mutable streaming = true
            let visibleReasoning = VisibleReasoningCapture(65_536)

            let context =
                context executionId call observation (fun delta ->
                    lock streamGate (fun () ->
                        if streaming && request.purpose = ModelPurpose.Respond then
                            if delta.reasoning then
                                visibleReasoning.Append delta.text

                            notify (RuntimeEvent.Delta delta)))

            try
                let! outcome, physicalWork =
                    executeWithDeadline context cancellation (fun token ->
                        (modelFor request).turn context request token)

                let summary =
                    lock streamGate (fun () ->
                        streaming <- false
                        visibleReasoning.Snapshot())

                let recorded =
                    match outcome with
                    | CallOutcome.Returned response when response.visibleReasoning.IsNone && summary.Length > 0 ->
                        CallOutcome.Returned
                            { response with
                                visibleReasoning = Some summary }
                    | _ -> outcome

                return recorded, physicalWork
            finally
                lock streamGate (fun () -> streaming <- false)
        }

    let composeRequest (session: Session) prefix =
        let inputs = store.PendingInputs session.id |> require

        let history, envelopes =
            store.Conversation(session.id, settings.contentLimits) |> require

        let goal = store.Goal session.id |> require |> Option.filter Goal.isOpen

        let declarations =
            ToolAdapter.offered
                settings.toolPublication
                goal.IsSome
                (store.ToolSelection session.id |> require)
                session
                settings.tools

        let prefixDigest =
            Serialization.encode (prefix, session.binding.workingDirectory, declarations)
            |> ContentDigest.compute
            |> ContentDigest.toText

        { session = session.id
          binding = session.binding
          prefix = prefix
          purpose = ModelPurpose.Respond
          prefixDigest = prefixDigest
          tools = declarations
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes
          inputs = inputs |> List.map (fun (input: Input) -> input.id) }

    let preparationKey (session: Session) =
        { binding = session.binding
          epoch = store.PresentationEpoch session.id |> require
          cancelPosition = (store.Controls session.id |> require).cancelPosition }

    let tryMakeRequest (session: Session) =
        let key = preparationKey session

        match preparations.TryGetValue session.id with
        | true, preparation when not preparation.work.IsCompleted -> None
        | true, preparation ->
            preparations.TryRemove session.id |> ignore

            // Check the generation before observing a failure from the old scope.
            if preparation.key <> key then
                estimates.TryRemove session.id |> ignore
                raise (DispatchException DispatchError.StaleRequest)

            let sources = preparation.work.GetAwaiter().GetResult() |> Database.requireDispatch

            match key.epoch with
            | Some epoch ->
                store.RecordPresentationForDispatch(
                    settings.contentLimits,
                    session.id,
                    epoch,
                    expectedBinding = session.binding,
                    expectedCancelPosition = key.cancelPosition
                )
                |> Database.requireDispatch
            | None -> ()

            let request = composeRequest session sources

            let estimateKey = preparationKey session
            let estimated = Context.estimate request

            estimates[session.id] <-
                { key = estimateKey
                  tokens = estimated }

            Some(request, estimated, key.cancelPosition)
        | _ ->
            let work =
                Task.Run(fun () ->
                    try
                        Ok(settings.prefix session)
                    with
                    | :? DispatchException as failure -> Error failure.Error
                    | :? StoreFailure -> reraise ()
                    | failure -> Error(DispatchError.Rejected failure.Message))

            preparations[session.id] <- { key = key; work = work }

            work.ContinueWith(
                (fun (_: Task<_>) -> wake ()),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            )
            |> ignore

            None

    let state (call: Call) =
        store.CallState call.id
        |> require
        |> function
            | "settled" -> CallState.Settled
            | "blocked" -> CallState.Blocked
            | "running" -> CallState.Running
            | _ -> CallState.Admitted

    let presentOutcome outcome =
        let present body =
            store.PresentContent(settings.contentLimits, settings.inlineResultBytes, body)
            |> require

        let presentProblem (value: Problem) =
            { value with
                detail = present value.detail }

        match outcome with
        | CallOutcome.Returned(ToolOutput.Content body) ->
            CallOutcome.Returned(ToolOutput.Content(Option.map present body))
        | CallOutcome.Refused value -> CallOutcome.Refused(presentProblem value)
        | CallOutcome.Failed value -> CallOutcome.Failed(presentProblem value)
        | CallOutcome.Indeterminate value -> CallOutcome.Indeterminate(presentProblem value)

    let retireEndedGoal session at =
        if store.RetireEndedGoal(session, settings.contentLimits, at) |> require then
            notify (RuntimeEvent.SessionChanged session)

    let commitResult (pending: RunningOperation) result =
        let call, observation = pending.call, pending.observation
        let at = settings.clock ()

        match result with
        | ModelResult(outcome, _) ->
            retireEndedGoal call.session at

            let request =
                observation.request
                |> Option.defaultWith (fun () -> invalidOp "Model request is missing.")

            match request.purpose, outcome with
            | ModelPurpose.Compact _, _ ->
                { observation =
                    store.CompleteCompaction(
                        settings.contentLimits,
                        min settings.context.summaryBytes (max 1L (settings.contentLimits.maxInlineUtf8Bytes - 512L)),
                        observation.id,
                        outcome,
                        at
                    )
                    |> require
                  admitted = []
                  replies = [] }
            | ModelPurpose.Respond, CallOutcome.Returned response ->
                let completed, admitted, replies =
                    store.CommitTurn(settings.contentLimits, observation.id, response, toolResources, at)
                    |> require

                { observation = completed
                  admitted = admitted
                  replies = replies }
            | _ ->
                let recorded =
                    match outcome with
                    | CallOutcome.Refused detail -> CallOutcome.Refused detail
                    | CallOutcome.Failed detail -> CallOutcome.Failed detail
                    | CallOutcome.Indeterminate detail -> CallOutcome.Indeterminate detail
                    | CallOutcome.Returned _ -> invalidOp "Unexpected model outcome."

                { observation = store.FailTurn(observation.id, recorded, at) |> require
                  admitted = []
                  replies = [] }
        | ToolResult(outcome, _) ->
            let completed, _ =
                store.WithContentLock(fun () ->
                    store.CompleteTool(settings.contentLimits, observation.id, presentOutcome outcome, at)
                    |> require)

            { observation = completed
              admitted = []
              replies = [] }

    let finishResult (pending: RunningOperation) (committed: CommittedResult) =
        let call = pending.call
        // Build the notifications before publishing any of them. A failed read can
        // retry this finish without replaying the already committed transaction.
        let currentState = state call

        let events =
            [ yield RuntimeEvent.CallChanged(call, Some committed.observation, currentState)
              for admitted in committed.admitted do
                  yield RuntimeEvent.CallChanged(admitted, None, CallState.Admitted)
              if not committed.replies.IsEmpty then
                  yield RuntimeEvent.Reply(call, committed.observation, committed.replies)

              match call.target with
              | CallTarget.Tool(tool, _) when tool.name = GoalTool.toolName ->
                  match store.Goal call.session |> require with
                  | Some goal when Goal.isOpen goal && goal.continuations >= settings.limits.maxGoalContinuations ->
                      yield
                          RuntimeEvent.Problem(
                              call.session,
                              "Goal continuation allowance exhausted. Use resume to authorize another bounded run."
                          )
                  | _ -> ()
              | _ -> () ]

        for event in events do
            notify event

    // An operation can fail after its configured deadline closed the wait. Its outcome is already
    // recorded as unknown; report the late failure as evidence, but keep ledger failures fatal.
    let observeLateFailure (call: Call) (work: Task) =
        match work.Exception with
        | null -> ()
        | failure ->
            match
                failure.Flatten().InnerExceptions
                |> Seq.tryFind (fun inner -> inner :? StoreFailure)
            with
            | Some ledger -> ExceptionDispatchInfo.Capture(ledger).Throw()
            | None ->
                notify (
                    RuntimeEvent.Problem(
                        call.session,
                        "An operation that outlived its CallObservation later failed: "
                        + failure.GetBaseException().Message
                    )
                )

    let collectOutcome (pending: RunningOperation) result =

        let committed =
            match pending.committed with
            | Some completed -> completed
            | None ->
                let completed = commitResult pending result
                pending.committed <- Some completed
                completed

        finishResult pending committed

        if pending.call.target = CallTarget.Model then
            let continues =
                match committed.observation.outcome with
                | Some(CallOutcome.Returned(InvocationOutput.Model response)) ->
                    pending.observation.request
                    |> Option.exists (fun request -> request.purpose <> ModelPurpose.Respond)
                    || response.stopReason <> StopReason.Natural
                    || response.items
                       |> List.exists (function
                           | ModelItem.Text _ -> false
                           | _ -> true)
                | _ -> false

            if not continues then
                executions.Remove pending.call.session |> ignore

        // Keep read-only clients busy between releasing this result and scanning
        // the child reports made ready by its commit.
        Volatile.Write(&completionNeedsScan, true)
        running.TryRemove pending.call.id |> ignore
        pending.cancellation.Release()

        let physicalWork =
            match result with
            | ModelResult(_, work)
            | ToolResult(_, work) -> work

        let physicalWork =
            [ yield! Option.toList physicalWork
              yield! Option.toList pending.cancellation.Pending ]
            |> function
                | [] -> None
                | [ work ] -> Some work
                | tasks -> Some(Task.WhenAll tasks)

        physicalWork
        |> Option.iter (fun work ->
            if not work.IsCompleted then
                physical[pending.call.id] <- pending.call, work
                work.ContinueWith((fun (_: Task) -> wake ()), TaskScheduler.Default) |> ignore
            elif work.IsFaulted then
                observeLateFailure pending.call work)


    let collectResult (pending: RunningOperation) =
        collectOutcome pending (pending.work.GetAwaiter().GetResult())

    let registerOperation
        cancelPosition
        (call: Call)
        observation
        (invoke: CallId -> CancellationToken -> Task<OperationResult>)
        cancellation
        =
        let executionId = executionFor call cancelPosition
        lastAdmission <- Some call.session
        admittedInRound <- true
        notify (RuntimeEvent.CallChanged(call, Some observation, CallState.Running))

        let cancel = OperationCancellation cancellation

        let work =
            Task.Run<OperationResult>((fun () -> invoke executionId cancel.Token), CancellationToken.None)

        running[call.id] <-
            { call = call
              observation = observation
              cancellation = cancel
              work = work
              committed = None }

        work.ContinueWith(
            (fun (_: Task<_>) -> wake ()),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    let startModel cancelPosition call observation request cancellation =
        registerOperation
            cancelPosition
            call
            observation
            (fun executionId token ->
                task {
                    let! outcome, physical = executeModel executionId call observation request token
                    return ModelResult(outcome, physical)
                })
            cancellation

    let startTool cancelPosition call observation cancellation =
        registerOperation
            cancelPosition
            call
            observation
            (fun executionId token ->
                task {
                    let! outcome, physical = executeTool executionId call observation token
                    return ToolResult(outcome, physical)
                })
            cancellation

    let physicallyEligible (call: Call) =
        physical.Values
        |> Seq.forall (fun (other, work) ->
            work.IsCompleted
            || (other.id <> call.id
                && (call.resources.exclusionKey.IsNone
                    || call.resources.exclusionKey <> other.resources.exclusionKey)))

    let hasCapacity target resources =
        let occupied =
            seq {
                yield! running.Values |> Seq.map _.call

                yield!
                    physical.Values
                    |> Seq.choose (fun (call, work) -> if work.IsCompleted then None else Some call)
            }
            |> Seq.filter (fun call -> call.resources.consumesSlot)
            |> Seq.distinctBy _.id
            |> Seq.toArray

        (not (resources.consumesSlot)
         || occupied.Length < settings.limits.maxRunningCalls)
        && (target <> CallTarget.Model
            || (occupied
                |> Array.filter (fun call -> call.target = CallTarget.Model)
                |> Array.length) < settings.limits.maxProviderTurns)

    let reportDispatch session error =
        if error = DispatchError.BudgetInsufficient then
            store.PauseBudget session |> require

        let error = DispatchError.message error

        match dispatchProblems.TryGetValue session with
        | true, previous when previous = error -> ()
        | _ ->
            dispatchProblems[session] <- error
            notify (RuntimeEvent.Problem(session, error))

    let prepareSession sessionId =
        retireEndedGoal sessionId (settings.clock ())

    let hasWork includePhysical =
        let hasWorkers () =
            Volatile.Read(&completionNeedsScan)
            || not preparations.IsEmpty
            || not running.IsEmpty
            || not childCleanups.IsEmpty
            || (includePhysical
                && physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))

        hasWorkers ()
        || store.WithConnection(fun _ ->
            // Read committed operations under one store lock, including starts awaiting worker registration.
            (store.ActiveCalls()
             |> require
             |> List.exists (fun (call, state) ->
                 state = "running"
                 || (state = "admitted"
                     && (store.ToolReadiness(call) |> require) = ToolReadiness.Ready)))
            || (store.SchedulingSessions()
                |> require
                |> List.exists (fun session ->
                    let state = store.SessionState session |> require
                    let controls = store.Controls session |> require

                    state = "runnable"
                    || state = "running"
                    || (not controls.ended
                        && not controls.paused
                        && not controls.stopped
                        && not controls.budgetPaused
                        && (store.HasContinuation session |> require))))
            || (store.HasPendingChildReport(includeSuspended = closeChild.IsNone) |> require))
        || hasWorkers ()

    /// A stale preparation counts as progress because composition reruns.
    let launch sessionId start prepared cancellation =
        match prepared with
        | Ok(call, observation) ->
            start call observation cancellation
            true
        | Error DispatchError.StaleRequest -> true
        | Error reason ->
            reportDispatch sessionId reason
            false

    let pauseForContext sessionId detail =
        store.RecordContextNotice(settings.contentLimits, sessionId, detail, true)
        |> require
        |> RuntimeEvent.Notice
        |> notify

    let cancelStoppedOperations sessionId =
        for pending in running.Values do
            if
                pending.call.session = sessionId
                && not pending.cancellation.IsCancellationRequested
                && (store.CallCancelled pending.call.id |> require)
            then
                pending.cancellation.Cancel() |> ignore

    let dispatchReadyTools sessionId cancelPosition cancellation =
        store.ReadyTools(sessionId)
        |> require
        |> List.exists (fun call ->
            if hasCapacity call.target call.resources && physicallyEligible call then
                store.StartToolForDispatch(call.id, settings.clock ())
                |> fun claimed -> launch sessionId (startTool cancelPosition) claimed cancellation
            else
                false)

    let fitPending (session: Session) (request: TurnRequest) cancelPosition =
        let included = Set.ofList request.inputs

        let pending =
            store.PendingInputs session.id
            |> require
            |> List.filter (fun input -> Set.contains input.id included)

        match Context.fitPending settings.context.windowTokens settings.limits.maxOutputTokens request pending with
        | Error reason -> Failed(DispatchError.Rejected reason)
        | Ok fitted ->
            if fitted.inputs.IsEmpty then
                Idle false
            else
                Ready(fitted, cancelPosition)

    let planTurn (session: Session) (controls: ControlState) rejected =
        try
            match tryMakeRequest session with
            | None -> Idle true
            | Some(request, estimated, cancelPosition) ->
                let maxOutput = settings.limits.maxOutputTokens

                let compaction =
                    if
                        Context.wantsCompaction settings.context maxOutput controls.compactRequested rejected estimated
                    then
                        store.CompactionRequest(
                            request,
                            request.conversation.Length - request.inputs.Length,
                            settings.context.windowTokens,
                            settings.context.summaryBytes,
                            settings.contentLimits
                        )
                        |> require
                    else
                        None

                match
                    Context.turnPlan
                        settings.context
                        maxOutput
                        controls.compactRequested
                        rejected
                        estimated
                        compaction.IsSome
                with
                | TurnPlan.Send -> Ready(request, cancelPosition)
                | TurnPlan.Compact ->
                    let compact = compaction.Value

                    Ready(compact, cancelPosition)
                | TurnPlan.FitPending -> fitPending session request cancelPosition
                | TurnPlan.Unchanged ->
                    store.RecordContextNotice(
                        settings.contentLimits,
                        session.id,
                        "Context unchanged: no complete history prefix is eligible for compaction.",
                        false
                    )
                    |> require
                    |> RuntimeEvent.Notice
                    |> notify

                    Idle true
                | TurnPlan.Refuse ->
                    Failed(
                        DispatchError.Rejected
                            "The request cannot fit the context window without dropping input or splitting a tool round. Reduce the input or increase the configured context window."
                    )
        with
        | :? DispatchException as failure when failure.Error = DispatchError.StaleRequest -> Idle true
        | :? DispatchException as failure -> Failed failure.Error
        | :? StoreFailure -> reraise ()
        | failure -> Failed(DispatchError.Rejected failure.Message)

    let startTurn (session: Session) controls rejected cancellation =
        match planTurn session controls rejected with
        | Idle progressed -> progressed
        | Failed reason ->
            pauseForContext session.id (DispatchError.message reason)
            false
        | Ready(request, cancelPosition) ->

            let claimed =
                match request.purpose with
                | ModelPurpose.Respond ->
                    store.BeginModelStepForDispatch(request, settings.clock (), expectedCancelPosition = cancelPosition)
                | ModelPurpose.Compact _ ->
                    store.BeginCompactionForDispatch(
                        request,
                        settings.clock (),
                        expectedBinding = session.binding,
                        expectedCancelPosition = cancelPosition
                    )

            if Result.isOk claimed then
                dispatchProblems.Remove session.id |> ignore

            launch
                session.id
                (fun call observation token -> startModel cancelPosition call observation request token)
                claimed
                cancellation

    let prepareGoalWork sessionId =
        match store.PrepareContinuation(sessionId, settings.contentLimits) with
        | Error reason ->
            reportDispatch sessionId (DispatchError.Rejected reason)
            false
        | Ok None -> false
        | Ok(Some _) ->
            notify (RuntimeEvent.SessionChanged sessionId)

            match store.Goal sessionId |> require with
            | Some goal when goal.continuations >= settings.limits.maxGoalContinuations ->
                notify (
                    RuntimeEvent.Problem(
                        sessionId,
                        "Goal continuation allowance exhausted. Use resume to authorize another bounded run."
                    )
                )
            | _ -> ()

            true

    /// With no model request in flight, starts the next turn or compaction, or advances the goal.
    let advanceSession sessionId (controls: ControlState) cancellation =
        let waitingForContext = store.WaitingForContext sessionId |> require

        let activeModel = store.ModelInFlight sessionId |> require

        let modelStillRunning =
            physical.Values
            |> Seq.exists (fun (call, work) ->
                call.session = sessionId
                && call.target = CallTarget.Model
                && not work.IsCompleted)

        if
            activeModel
            || modelStillRunning
            || not (hasCapacity CallTarget.Model (CallResources.execution None))
            || (store.HasUnobservedToolResults sessionId |> require)
        then
            false
        else if store.HasUsefulInput sessionId |> require || controls.compactRequested then
            let session =
                store.Session sessionId
                |> require
                |> Option.defaultWith (fun () -> invalidOp "Session not found.")

            startTurn session controls waitingForContext.IsSome cancellation
        else
            executions.Remove sessionId |> ignore
            prepareGoalWork sessionId

    member _.Wake() = wake ()

    member private _.RecoverCore() =
        if
            not running.IsEmpty
            || not childCleanups.IsEmpty
            || not preparations.IsEmpty
            || (physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))
        then
            invalidOp "Recovery requires an Execution with no active work."

        store.AbandonRunning(settings.contentLimits, settings.clock ()) |> require
        executions.Clear()

    member internal this.Recover() =
        use _owner = ownScheduler ()
        this.RecoverCore()

    member private _.Maintain(cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()

        for pair in running.ToArray() do
            if pair.Value.work.IsCompleted then
                collectResult pair.Value


        maintainChildCleanup cancellation

        store.AdvanceChildren(settings.contentLimits, settings.clock (), canClose = canCloseChild)
        |> require
        |> ignore

        Volatile.Write(&completionNeedsScan, false)

        for KeyValue(session, (generation, _)) in executions |> Seq.toArray do
            let controls = store.Controls session |> require

            if
                controls.ended
                || controls.paused
                || controls.stopped
                || controls.budgetPaused
                || controls.cancelPosition <> generation
            then
                executions.Remove session |> ignore

        for pair in estimates.ToArray() do
            match store.Session pair.Key |> require with
            | Some session when not (store.Controls session.id |> require).ended -> ()
            | _ -> estimates.TryRemove pair.Key |> ignore

        for pair in preparations.ToArray() do
            if pair.Value.work.IsCompleted then
                match store.Session pair.Key |> require with
                | Some session ->
                    let controls = store.Controls session.id |> require

                    if
                        controls.ended
                        || controls.paused
                        || controls.stopped
                        || controls.budgetPaused
                        || preparationKey session <> pair.Value.key
                        || (not controls.compactRequested
                            && not (store.HasUsefulInput session.id |> require))
                    then
                        preparations.TryRemove pair.Key |> ignore
                | None -> preparations.TryRemove pair.Key |> ignore

        for pair in physical.ToArray() do
            let call, work = pair.Value

            if work.IsCompleted then
                physical.TryRemove pair.Key |> ignore
                observeLateFailure call work

        match historyBytes with
        | Some maximum when settings.clock () >= retentionAt ->
            // Client captures can be retained before admission. Online maintenance
            // only prunes ledger payloads; startup/shutdown own content collection.
            let report = store.CleanHistory(maximum, 128, cleanContent = false) |> require
            let stalled = not report.budgetMet && report.removedRecords = 0

            let previous = Volatile.Read(&historyLimit)

            let current =
                if report.budgetMet then None
                elif stalled then Some report
                else previous

            Volatile.Write(&historyLimit, current)

            if current <> previous then
                notify (RuntimeEvent.HistoryLimit current)

            let (Instant now) = settings.clock ()
            retentionAt <- Instant(now + (if report.budgetMet || stalled then 60_000L else 0L))
        | _ -> ()

    member private _.StepSession(sessionId, cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()
        let controls = store.Controls sessionId |> require
        cancelStoppedOperations sessionId

        // One admission per visit. A blocked operation does not consume a slot.
        let progressed =
            if
                controls.ended
                || controls.paused
                || controls.stopped
                || controls.budgetPaused
                || childCleanups.ContainsKey sessionId
            then
                false
            elif dispatchReadyTools sessionId controls.cancelPosition cancellation then
                true
            else
                advanceSession sessionId controls cancellation

        notify (RuntimeEvent.SessionChanged sessionId)
        progressed

    member private this.StepCore(sessionId, cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()
        prepareSession sessionId
        this.Maintain cancellation
        this.StepSession(sessionId, cancellation)

    member internal this.Step(sessionId, cancellation: CancellationToken) =
        task {
            use _owner = ownScheduler ()
            return this.StepCore(sessionId, cancellation)
        }

    member internal this.RunUntilIdle(session, cancellation) =
        task {
            use _owner = ownScheduler ()
            let mutable active = true

            while active do
                let started = this.StepCore(session, cancellation)

                active <-
                    started
                    || preparations.ContainsKey session
                    || childCleanups.ContainsKey session
                    || (running.Values |> Seq.exists (fun pending -> pending.call.session = session))

                if active then
                    let! _ = pulse.WaitAsync(20, cancellation)
                    ()
        }

    member this.Run(cancellation: CancellationToken) =
        task {
            use _owner = ownScheduler ()
            // A rejected recovery must not drain work owned by an earlier test driver.
            use _changes = store.Changed.Subscribe(fun () -> wake ())
            this.RecoverCore()
            let mutable schedulerFailure: exn option = None

            try

                while not cancellation.IsCancellationRequested do

                    let sessions =
                        [ yield! store.SchedulingSessions() |> require
                          yield! preparations.Keys
                          yield! running.Values |> Seq.map (fun pending -> pending.call.session)
                          yield! physical.Values |> Seq.map (fun (call, _) -> call.session) ]
                        |> List.distinct
                        |> List.sort
                        |> fun sessions ->
                            match lastAdmission with
                            | None -> sessions
                            | Some previous ->
                                let after, before = sessions |> List.partition (fun session -> session > previous)
                                after @ before

                    admittedInRound <- false

                    for session in sessions do
                        prepareSession session

                    this.Maintain cancellation

                    for session in sessions do
                        this.StepSession(session, cancellation) |> ignore

                    let after, through = store.ChildReportCursor
                    // Keep wake signals until the whole maintenance scan finishes.
                    // Local delivery can require several bounded batches.
                    if admittedInRound then
                        // Revisit Sessions to fill remaining capacity without favoring the first Session.
                        do! Task.Yield()
                    elif after >= through then
                        let (Instant now) = settings.clock ()

                        let delay =
                            (if historyBytes.IsSome then Some retentionAt else None)
                            |> Option.map (fun (Instant due) -> int (min (int64 Int32.MaxValue) (max 0L (due - now))))
                            |> Option.defaultValue Timeout.Infinite

                        if delay = 0 && historyBytes.IsSome then
                            do! Task.Yield()

                        let! _ = pulse.WaitAsync(delay, cancellation)
                        ()
            with
            | :? OperationCanceledException as failure when
                cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                ->
                ()
            | failure -> schedulerFailure <- Some failure

            let mutable drainFailure: exn option = None

            try
                do! this.DrainCore(true)
            with failure ->
                drainFailure <- Some failure

            match schedulerFailure, drainFailure with
            | None, None -> ()
            | Some primary, Some cleanup -> raise (AggregateException(primary, cleanup))
            | Some failure, None
            | None, Some failure -> ExceptionDispatchInfo.Capture(failure).Throw()
        }

    member _.EstimateContext(sessionId) =
        // This query never takes scheduler ownership or reads instruction files.
        // Keep the last prepared estimate only while its authority generation matches.
        match estimates.TryGetValue sessionId with
        | true, estimate ->
            try
                match store.Session sessionId |> require with
                | Some session when
                    not (store.Controls sessionId |> require).ended
                    && preparationKey session = estimate.key
                    ->
                    Some estimate.tokens
                | _ -> None
            with
            | :? StoreFailure -> reraise ()
            | _ -> None
        | _ -> None

    member _.HistoryLimit = Volatile.Read(&historyLimit)

    member _.IsBusy = hasWork false

    /// Includes child reports and unfinished operations.
    member _.HasPendingWork = hasWork true

    member private _.DrainCore(shutdown) =
        task {
            executions.Clear()
            let elapsed = Stopwatch.StartNew()
            let failures = ResizeArray<exn>()
            let active = running.Values |> Seq.toArray
            let closing = childCleanups.ToArray()

            let preparing =
                preparations.Values
                |> Seq.map (fun source -> source.work :> Task)
                |> Seq.toArray

            let mutable expired = false

            let observe (work: Task) =
                work.ContinueWith((fun (completed: Task) -> completed.Exception |> ignore), TaskScheduler.Default)
                |> ignore

            let wait (tasks: Task array) =
                task {
                    let joined = Task.WhenAll tasks
                    let remaining = shutdownTimeout - elapsed.Elapsed

                    try
                        if joined.IsCompleted then
                            do! joined
                        elif remaining > TimeSpan.Zero then
                            do! joined.WaitAsync remaining
                        else
                            expired <- true
                    with
                    | :? TimeoutException when not joined.IsCompleted -> expired <- true
                    | _ -> () // Inspect every completed task below, including concurrent failures.

                    for work in tasks do
                        match work.Exception with
                        | null ->
                            if not work.IsCompleted then
                                observe work
                        | failure -> failures.AddRange(failure.Flatten().InnerExceptions)

                    observe joined
                }

            if shutdown then
                Volatile.Write(&closed, true)

                try
                    store.SuspendExecution(settings.contentLimits, settings.clock ()) |> require
                with failure ->
                    failures.Add failure

            let cancellations =
                Array.append
                    (active |> Array.map (fun pending -> pending.cancellation.Cancel()))
                    (closing |> Array.map (fun pair -> pair.Value.cancellation.Cancel()))

            do!
                wait (
                    Array.concat
                        [ active |> Array.map (fun pending -> pending.work :> Task)
                          preparing
                          closing |> Array.map (fun pair -> pair.Value.work :> Task)
                          cancellations ]
                )

            for pending in active do
                try
                    if pending.work.IsCompletedSuccessfully then
                        collectResult pending
                    elif not pending.work.IsCompleted then
                        let unknown =
                            problem
                                "Shutdown cleanup did not obtain an operation result. External effects are unknown; this operation will not be replayed."

                        let result =
                            match pending.call.target with
                            | CallTarget.Model -> ModelResult(CallOutcome.Indeterminate unknown, None)
                            | CallTarget.Tool _ -> ToolResult(CallOutcome.Indeterminate unknown, None)

                        collectOutcome pending result
                with failure ->
                    failures.Add failure

            for pair in closing do
                try
                    if pair.Value.work.IsFaulted then
                        childCleanups.TryRemove pair.Key |> ignore
                        pair.Value.cancellation.Release()
                    else
                        let outcome =
                            if pair.Value.work.IsCompletedSuccessfully then
                                pair.Value.work.Result
                            else
                                Error "Shutdown did not obtain a child cleanup result; owned resource state is unknown."

                        finishChildCleanup pair.Key pair.Value outcome
                with failure ->
                    failures.Add failure

            // Completed wrapper tasks can still own adapter work after a cancellation or deadline.
            if shutdown then
                do! wait (physical.Values |> Seq.map snd |> Seq.toArray)
                lock callbacks (fun () -> callbacksOpen <- false)
                physical.Clear()

            try
                store.AdvanceChildren(settings.contentLimits, settings.clock (), canClose = canCloseChild)
                |> require
                |> ignore

                Volatile.Write(&completionNeedsScan, false)
            with failure ->
                failures.Add failure

            preparations.Clear()

            if expired then
                failures.Add(
                    TimeoutException
                        "Shutdown cleanup exceeded its wait limit. Unfinished operation outcomes remain unknown."
                )

            if failures.Count > 0 then
                raise (AggregateException(failures))
        }

    member internal this.Drain() =
        task {
            use _owner = ownScheduler ()
            do! this.DrainCore(false)
        }
