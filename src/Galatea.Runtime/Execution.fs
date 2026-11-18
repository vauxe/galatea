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
open Galatea.Json

type ModelAdapter =
    { imageDetailPolicy: ImageDetailPolicy
      turn: OperationContext -> TurnRequest -> CancellationToken -> Task<CallOutcome<TurnResponse>> }

/// What a client shows for a tool Call. The tool derives it from its own arguments and latest returned text.
type CallSummary =
    {
        /// Short verb phrase, for example "Run" or "Read".
        action: string
        /// What the Call acts on, for example a command or a content digest.
        subject: string option
        /// Short result once the Call returned, for example "exit 1".
        outcome: string option
        /// Markdown request text shown with the Call, for example a host command under review.
        detail: string option
    }

module CallSummary =
    /// The first non-blank line of a text, trimmed.
    let firstLine (text: string) =
        text.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.tryPick (fun line ->
            let line = line.Trim()
            if line = "" then None else Some line)

    /// A tool that adds nothing: its name, and the first non-blank line of its returned text.
    let generic (request: ToolRequest) (returned: string option) =
        { action = request.name
          subject = None
          outcome = returned |> Option.bind firstLine
          detail = None }

/// A tool Call whose arguments were parsed once: what a client shows for it, the resources it holds
/// while it runs, and how to run it.
type PreparedCall =
    {
        /// The summary given the latest returned text, `None` before the Call returns or when it did not return.
        summary: string option -> CallSummary
        resources: CallResources
        run: OperationContext -> CancellationToken -> Task<CallOutcome<AgentContent option>>
    }

module internal GoalSummary =
    /// The `goal_decide` summary: its action.
    let summarize (request: ToolRequest) (returned: string option) =
        match StrictJson.decode<GoalToolArguments.Decision> (ExactText.value request.arguments) with
        | Ok decision ->
            { CallSummary.generic request returned with
                action = "Goal"
                subject = Some decision.action }
        | Error _ -> CallSummary.generic request returned

type ToolAdapter =
    { declaration: ToolDeclaration
      prepare: CallId -> ToolRequest -> Result<PreparedCall, string> }

module ToolAdapter =
    let available (session: Session) (adapter: ToolAdapter) =
        adapter.declaration.name = GoalTool.toolName
        || Set.contains adapter.declaration.name session.binding.tools

    let offered hasGoal (session: Session) (adapters: ToolAdapter list) =
        let declarations =
            adapters
            |> List.filter (fun tool -> available session tool)
            |> List.map _.declaration

        if hasGoal then
            GoalTool.declaration :: declarations
        else
            declarations

    /// Summaries for a client projection, prepared again from retained arguments.
    /// Unknown tools and arguments that no longer prepare get `CallSummary.generic`.
    let summarizer (adapters: ToolAdapter list) =
        let adapters =
            adapters
            |> List.map (fun adapter -> adapter.declaration.name, adapter)
            |> Map.ofList

        fun (id: CallId) (request: ToolRequest) returned ->
            if request.name = GoalTool.toolName then
                GoalSummary.summarize request returned
            else
                match
                    Map.tryFind request.name adapters
                    |> Option.map (fun adapter -> adapter.prepare id request)
                with
                | Some(Ok prepared) -> prepared.summary returned
                | _ -> CallSummary.generic request returned

    let prepare id call adapter =
        try
            adapter.prepare id call
        with
        | :? StoreFailure -> reraise ()
        // boundary: Tool adapter preparation isolates unexpected adapter exceptions as preparation errors.
        | failure -> Error("Tool could not be prepared: " + failure.Message)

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
      prefix: Session -> Result<AgentContent, string>
      notify: RuntimeEvent -> unit
      clock: unit -> Instant
      operationTimeout: TimeSpan
      inlineResultBytes: int64
      limits: ExecutionLimits }

/// A failure here is a programming error, not bad stored data or bad input.
module internal Invariant =
    let hold (result: Result<'value, string>) =
        Result.defaultWith (fun error -> invalidOp ("Invariant violated: " + error)) result

module Content =
    let text limits value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.bind (fun text -> Ok(ContentPart.Text text))
        |> Result.mapError _.Message
        |> Result.bind (fun part -> AgentContent.tryCreate limits [ part ] |> Result.mapError _.Message)

    // Adapter results are bounded after execution, without changing the outcome.
    let result parts =
        AgentContent.tryCreate
            { maxParts = Int32.MaxValue
              maxInlineUtf8Bytes = Int64.MaxValue
              maxReferencedBytes = Int64.MaxValue
              maxPreviewUtf8Bytes = Int64.MaxValue }
            parts
        |> Result.mapError _.Message
        |> Invariant.hold

    let resultText value =
        ExactText.tryCreate Int64.MaxValue value
        |> Result.mapError _.Message
        |> Invariant.hold
        |> ContentPart.Text
        |> List.singleton
        |> result

    let preview content =
        AgentContent.parts content
        |> List.map (function
            | ContentPart.Text text -> ExactText.value text
            | ContentPart.Image(reference, _)
            | ContentPart.Media reference
            | ContentPart.Reference reference -> ExactContentRef.describe reference)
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
      cancel: CancelBoundary }

type private PendingPreparation =
    { key: PreparationKey
      work: Task<Result<AgentContent, DispatchError>> }

type private PreparedEstimate = { key: PreparationKey; tokens: int64 }

type private OperationResult =
    | ModelResult of CallOutcome<TurnResponse> * Task option
    | ToolResult of CallOutcome<AgentContent option> * Task option

/// The outcome of preparing a new model request for a Session.
type private TurnStep =
    | Idle of progressed: bool
    | Ready of TurnRequest * cancel: CancelBoundary
    | Failed of DispatchError

type private CommittedResult =
    { observation: CallObservation
      admitted: Call list
      replies: AgentContent list }

/// Owns worker launch, cancellation callbacks, wakeup, and the task retained after logical completion.
type private OwnedOperation<'result>
    (parent: CancellationToken, wake: unit -> unit, invoke: CancellationToken -> Task<'result>) =
    let source = new CancellationTokenSource()
    let token = source.Token
    let cancellation = lazy (source.CancelAsync())
    let registration = parent.Register(fun () -> cancellation.Value |> ignore)

    let work = Task.Run<'result>((fun () -> invoke token), CancellationToken.None)

    do
        work.ContinueWith(
            (fun (_: Task<_>) -> wake ()),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    member _.Work = work
    member _.IsCancellationRequested = source.IsCancellationRequested
    member _.Cancel() = cancellation.Value

    member private _.Pending =
        if cancellation.IsValueCreated then
            Some cancellation.Value
        else
            None

    member this.Release(physicalWork: Task option) =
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

        match Option.toList physicalWork @ Option.toList this.Pending with
        | [] -> None
        | [ pending ] -> Some pending
        | pending -> Some(Task.WhenAll pending)

type private RunningOperation =
    { call: Call
      observation: CallObservation
      operation: OwnedOperation<OperationResult>
      mutable committed: CommittedResult option }

type private ChildCleanup =
    { response: CallId option
      operation: OwnedOperation<Result<unit, string>> }

/// Owns asynchronous instruction reads and the estimates valid for their preparation scope.
type private RequestPreparation(store: Store, settings: ExecutionSettings, preservesReplay, wake: unit -> unit) =
    let preparations = ConcurrentDictionary<SessionId, PendingPreparation>()
    let estimates = ConcurrentDictionary<SessionId, PreparedEstimate>()

    let composeRequest (session: Session) prefix =
        let inputs, history, envelopes, hasGoal, anchor =
            store.RequestContext session |> Dispatch.propagate

        let declarations = ToolAdapter.offered hasGoal session settings.tools

        let prefixDigest =
            Serialization.encode (prefix, session.binding.workingDirectory, declarations)
            |> ContentDigest.compute
            |> ContentDigest.toText

        { facts =
            { session = session.id
              binding = session.binding
              imageDetailPolicy = (settings.model session.binding).imageDetailPolicy
              prefix = prefix
              purpose = ModelPurpose.Respond
              prefixDigest = prefixDigest
              tools = declarations
              inputs = inputs |> List.map (fun (input: Input) -> input.id) }
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes },
        anchor,
        inputs

    let preparationKey (session: Session) =
        { binding = session.binding
          epoch = store.PresentationEpoch session.id |> Stored.corruptOnError
          cancel = ControlState.boundary (store.Controls session.id |> Stored.corruptOnError) }

    member _.TryRequest(session: Session) =
        let key = preparationKey session

        match preparations.TryGetValue session.id with
        | true, preparation when not preparation.work.IsCompleted -> None
        | true, preparation ->
            preparations.TryRemove session.id |> ignore

            // Check the generation before observing a failure from the old scope.
            if preparation.key <> key then
                estimates.TryRemove session.id |> ignore
                raise (DispatchException DispatchError.StaleRequest)

            let sources = preparation.work.GetAwaiter().GetResult() |> Dispatch.propagate

            match key.epoch with
            | Some epoch ->
                store.RecordPresentation(
                    settings.contentLimits,
                    session.id,
                    epoch,
                    expectedBinding = session.binding,
                    expectedCancel = key.cancel
                )
                |> Dispatch.propagate
            | None -> ()

            let request, anchor, inputs = composeRequest session sources
            let anchor = Context.replayAnchor preservesReplay request anchor

            let estimateKey = preparationKey session
            let estimated = Context.estimateWith anchor request

            estimates[session.id] <-
                { key = estimateKey
                  tokens = estimated }

            Some(request, anchor, estimated, key.cancel, inputs)
        | _ ->
            let work =
                Task.Run(fun () ->
                    try
                        settings.prefix session |> Result.mapError DispatchError.Rejected
                    with
                    | :? DispatchException as failure -> Error failure.Error
                    | :? StoreFailure -> reraise ()
                    // boundary: Background prefix reader turns unexpected host read failures into rejected dispatch.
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

    member _.Prune() =
        for pair in estimates.ToArray() do
            match store.Session pair.Key |> Stored.corruptOnError with
            | Some session when not (ControlState.ended (store.Controls session.id |> Stored.corruptOnError)) -> ()
            | _ -> estimates.TryRemove pair.Key |> ignore

        for pair in preparations.ToArray() do
            if pair.Value.work.IsCompleted then
                match store.Session pair.Key |> Stored.corruptOnError with
                | Some session ->
                    let controls = store.Controls session.id |> Stored.corruptOnError

                    if
                        not (ControlState.permitsDispatch controls)
                        || preparationKey session <> pair.Value.key
                        || (not controls.compactRequested
                            && not (store.HasUsefulInput session.id |> Stored.corruptOnError))
                    then
                        preparations.TryRemove pair.Key |> ignore
                | None -> preparations.TryRemove pair.Key |> ignore

    member _.Estimate(sessionId) =
        // This query never takes scheduler ownership or reads instruction files.
        // Keep the last prepared estimate only while its authority generation matches.
        match estimates.TryGetValue sessionId with
        | true, estimate ->
            try
                match store.Session sessionId |> Stored.corruptOnError with
                | Some session when
                    not (ControlState.ended (store.Controls sessionId |> Stored.corruptOnError))
                    && preparationKey session = estimate.key
                    ->
                    Some estimate.tokens
                | _ -> None
            with
            | :? StoreFailure -> reraise ()
            // boundary: Best-effort context estimate returns None on transient read failure while preserving StoreFailure.
            | _ -> None
        | _ -> None

    member _.HasPending = not preparations.IsEmpty
    member _.Contains(session) = preparations.ContainsKey session
    member _.Sessions = preparations.Keys

    member _.PendingTasks =
        preparations.Values
        |> Seq.map (fun pending -> pending.work :> Task)
        |> Seq.toArray

    member _.Clear() = preparations.Clear()

type Execution
    (
        store: Store,
        settings: ExecutionSettings,
        ?historyBytes: int64,
        ?shutdownTimeout: TimeSpan,
        ?closeChild: SessionId -> CancellationToken -> Task<Result<unit, string>>,
        ?preservesReplay: TurnRequest -> int -> bool
    ) =

    let shutdownTimeout = defaultArg shutdownTimeout (TimeSpan.FromSeconds 5.)
    let callbacks = obj ()
    let mutable callbacksOpen = true
    let mutable closed = false
    let mutable schedulerOwner = 0
    let mutable completionNeedsScan = false
    let mutable lastAdmission: SessionId option = None
    let mutable admittedInRound = false
    let running = ConcurrentDictionary<CallId, RunningOperation>()
    let physical = ConcurrentDictionary<CallId, Call * Task>()
    let childCleanups = ConcurrentDictionary<SessionId, ChildCleanup>()
    let closedChildResources = ConcurrentDictionary<SessionId, CallId option>()
    let dispatchProblems = Dictionary<SessionId, string>()
    let changedSessions = HashSet<SessionId>()
    let mutable publishedVersion = -1L
    let pulse = new SemaphoreSlim(0, 1)
    let progress = ChangeSignal()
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
        progress.Pulse()

        try
            pulse.Release() |> ignore
        with :? SemaphoreFullException ->
            ()

    let preservesReplay = defaultArg preservesReplay (fun _ _ -> true)
    let preparation = RequestPreparation(store, settings, preservesReplay, wake)

    let goalTool =
        { declaration = GoalTool.declaration
          prepare =
            fun _ call ->
                Ok
                    { summary = GoalSummary.summarize call
                      resources = CallResources.execution None
                      run =
                        fun _ _ ->
                            Task.FromResult(
                                CallOutcome.Returned(
                                    Some(
                                        Content.text settings.contentLimits "Goal decision received." |> Invariant.hold
                                    )
                                )
                            ) } }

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
            | Error _ -> Content.text settings.contentLimits "" |> Invariant.hold

        Problem.create body

    let publish value =
        try
            settings.notify value
        with
        | :? StoreFailure -> reraise ()
        // boundary: Observer notification faults must not abort scheduler progress; StoreFailure still propagates.
        | _ -> ()

    let notify value =
        match value with
        | RuntimeEvent.SessionChanged session -> changedSessions.Add session |> ignore
        | RuntimeEvent.CallChanged(call, _, _) ->
            changedSessions.Add call.session |> ignore
            publish value
        | _ -> publish value

    let publishSessionChanges visited =
        let version = store.ChangeVersion

        if version <> publishedVersion then
            changedSessions.UnionWith visited

        publishedVersion <- version
        let sessions = changedSessions |> Seq.sort |> Seq.toArray
        changedSessions.Clear()

        for session in sessions do
            publish (RuntimeEvent.SessionChanged session)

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
            |> Stored.corruptOnError
            |> Option.iter (RuntimeEvent.Notice >> notify)

        // Keep script drain busy until this cleanup result has been scanned for child report delivery.
        Volatile.Write(&completionNeedsScan, true)
        childCleanups.TryRemove session |> ignore
        pending.operation.Release None |> ignore
        notify (RuntimeEvent.SessionChanged session)

    let maintainChildCleanup cancellation =
        match closeChild with
        | None -> ()
        | Some cleanup ->
            for pair in childCleanups.ToArray() do
                if pair.Value.operation.Work.IsCompleted then
                    finishChildCleanup pair.Key pair.Value (pair.Value.operation.Work.GetAwaiter().GetResult())

            for session, response in store.ChildClosures() |> Stored.corruptOnError do
                if not (canCloseChild session response) && not (childCleanups.ContainsKey session) then
                    closedChildResources.TryRemove session |> ignore

                    childCleanups[session] <-
                        { response = response
                          operation =
                            OwnedOperation(
                                cancellation,
                                wake,
                                fun token ->
                                    task {
                                        try
                                            return! cleanup session token
                                        with
                                        | :? StoreFailure as failure -> return raise failure
                                        // boundary: Child resource cleanup converts external failure to Error so cleanup suspends safely.
                                        | failure -> return Error failure.Message
                                    }
                            ) }

            for session in closedChildResources.Keys do
                if ControlState.ended (store.Controls session |> Stored.corruptOnError) then
                    closedChildResources.TryRemove session |> ignore

    let toolResources id (call: ToolRequest) =
        match Map.tryFind call.name tools with
        | None -> Error "Tool adapter is unavailable."
        | Some adapter -> ToolAdapter.prepare id call adapter |> Result.map _.resources

    let context (call: Call) (observation: CallObservation) emit =
        let (Instant now) = settings.clock ()

        { session = call.session
          binding = observation.request |> Option.map _.binding |> Option.defaultValue call.binding
          callId = call.id
          deadline = Instant(now + int64 settings.operationTimeout.TotalMilliseconds)
          observeUsage =
            fun usage ->
                lock callbacks (fun () ->
                    if callbacksOpen then
                        store.ObserveUsage(observation.id, usage) |> Stored.corruptOnError)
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

                return CallOutcome.Refused(Problem.notStarted reason), None
            else
                timeout.CancelAfter(TimeSpan.FromMilliseconds(float (due - now)))

                try
                    let pending = invoke timeout.Token
                    physicalWork <- Some(pending :> Task)
                    let! outcome = pending.WaitAsync timeout.Token
                    return outcome, physicalWork
                with
                | :? StoreFailure as failure -> return raise failure
                // boundary: Uncaught adapter or deadline failure after invoke becomes Indeterminate while retaining physicalWork.
                | failure -> return CallOutcome.Indeterminate(problem failure.Message), physicalWork
        }

    let executeTool (call: Call) (observation: CallObservation) cancellation =
        let context = context call observation ignore

        executeWithDeadline context cancellation (fun token ->
            match call.target with
            | CallTarget.Tool(tool, _) ->
                match Map.tryFind tool.name tools with
                | Some adapter ->
                    let current =
                        store.Session call.session
                        |> Stored.corruptOnError
                        |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                    if
                        not (
                            ToolAdapter.available current adapter
                            && ToolAdapter.available { current with binding = call.binding } adapter
                        )
                    then
                        Task.FromResult(CallOutcome.Refused(problem "Session no longer grants this tool."))
                    else
                        match ToolAdapter.prepare call.id tool adapter with
                        | Ok prepared -> prepared.run context token
                        | Error reason -> Task.FromResult(CallOutcome.Refused(problem reason))
                | _ -> Task.FromResult(CallOutcome.Refused(problem "The requested tool is no longer available."))
            | _ -> invalidOp "Only tool Calls use external tool execution.")

    let executeModel (call: Call) (observation: CallObservation) (request: TurnRequest) cancellation =
        task {
            let streamGate = obj ()
            let mutable streaming = true
            let visibleReasoning = VisibleReasoningCapture(65_536)

            let context =
                context call observation (fun delta ->
                    lock streamGate (fun () ->
                        if streaming && request.purpose = ModelPurpose.Respond then
                            if delta.reasoning then
                                visibleReasoning.Append delta.text

                            notify (RuntimeEvent.Delta delta)))

            try
                let! outcome, physicalWork =
                    executeWithDeadline context cancellation (fun token ->
                        task {
                            use _provider = store.OwnProviderCall call.id
                            return! (modelFor request).turn context request token
                        })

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

    let state (call: Call) =
        store.CallState call.id |> Stored.corruptOnError


    let presentOutcome outcome =
        let present body =
            store.PresentContent(settings.contentLimits, settings.inlineResultBytes, body)
            |> Stored.corruptOnError

        let presentProblem (value: Problem) =
            { value with
                detail = present value.detail }

        match outcome with
        | CallOutcome.Returned body -> CallOutcome.Returned(Option.map present body)
        | CallOutcome.Refused value -> CallOutcome.Refused(presentProblem value)
        | CallOutcome.Failed value -> CallOutcome.Failed(presentProblem value)
        | CallOutcome.Indeterminate value -> CallOutcome.Indeterminate(presentProblem value)

    let retireEndedGoal session at =
        if
            store.RetireEndedGoal(session, settings.contentLimits, at)
            |> Stored.corruptOnError
        then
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
                    store.CompleteCompaction(settings.contentLimits, observation.id, outcome, at)
                    |> Stored.corruptOnError
                  admitted = []
                  replies = [] }
            | ModelPurpose.Respond, CallOutcome.Returned response ->
                let completed, admitted, replies =
                    store.CommitTurn(settings.contentLimits, observation.id, response, toolResources, at)
                    |> Stored.corruptOnError

                { observation = completed
                  admitted = admitted
                  replies = replies }
            | _ ->
                { observation = store.FailTurn(observation.id, outcome, at) |> Stored.corruptOnError
                  admitted = []
                  replies = [] }
        | ToolResult(outcome, _) ->
            let completed, _ =
                store.WithContentLock(fun () ->
                    store.CompleteTool(settings.contentLimits, observation.id, presentOutcome outcome, at)
                    |> Stored.corruptOnError)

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
                  match store.Goal call.session |> Stored.corruptOnError with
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

        // Keep read-only clients busy between releasing this result and scanning
        // the child reports made ready by its commit.
        Volatile.Write(&completionNeedsScan, true)
        running.TryRemove pending.call.id |> ignore

        let physicalWork =
            match result with
            | ModelResult(_, work)
            | ToolResult(_, work) -> work

        let physicalWork = pending.operation.Release physicalWork

        physicalWork
        |> Option.iter (fun work ->
            if not work.IsCompleted then
                physical[pending.call.id] <- pending.call, work
                work.ContinueWith((fun (_: Task) -> wake ()), TaskScheduler.Default) |> ignore
            elif work.IsFaulted then
                observeLateFailure pending.call work)


    let collectResult (pending: RunningOperation) =
        collectOutcome pending (pending.operation.Work.GetAwaiter().GetResult())

    let registerOperation (call: Call) observation (invoke: CancellationToken -> Task<OperationResult>) cancellation =
        lastAdmission <- Some call.session
        admittedInRound <- true
        notify (RuntimeEvent.CallChanged(call, Some observation, CallState.Running))

        running[call.id] <-
            { call = call
              observation = observation
              operation = OwnedOperation(cancellation, wake, invoke)
              committed = None }

    let startModel call observation request cancellation =
        registerOperation
            call
            observation
            (fun token ->
                task {
                    let! outcome, physical = executeModel call observation request token
                    return ModelResult(outcome, physical)
                })
            cancellation

    let startTool call observation cancellation =
        registerOperation
            call
            observation
            (fun token ->
                task {
                    let! outcome, physical = executeTool call observation token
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
            || (store.ProviderCapacityAvailable() |> Stored.corruptOnError))

    let reportDispatch session error =
        if error = DispatchError.BudgetInsufficient then
            store.PauseBudget session |> Stored.corruptOnError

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
            || preparation.HasPending
            || not running.IsEmpty
            || not childCleanups.IsEmpty
            || (includePhysical
                && physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))

        hasWorkers ()
        || (store.HasDispatchWork(closeChild.IsNone) |> Stored.corruptOnError)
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
        |> Stored.corruptOnError
        |> RuntimeEvent.Notice
        |> notify

    let cancelStoppedOperations sessionId =
        for pending in running.Values do
            if
                pending.call.session = sessionId
                && not pending.operation.IsCancellationRequested
                && (store.CallCancelled pending.call.id |> Stored.corruptOnError)
            then
                pending.operation.Cancel() |> ignore

    let dispatchReadyTools calls cancellation =
        calls
        |> List.exists (fun call ->
            if hasCapacity call.target call.resources && physicallyEligible call then
                store.StartTool(call.id, settings.clock ())
                |> fun claimed -> launch call.session startTool claimed cancellation
            else
                false)

    let planTurn (session: Session) (controls: ControlState) rejected =
        try
            match preparation.TryRequest session with
            | None -> Idle true
            | Some(request, anchor, estimated, cancel, inputs) ->
                let maxOutput = settings.limits.maxOutputTokens
                let window = settings.context.windowTokens

                let notice detail suspend =
                    match
                        store.RecordPlannedContextNotice(
                            settings.contentLimits,
                            request,
                            cancel,
                            controls.compactRequested,
                            detail,
                            suspend
                        )
                    with
                    | Ok input ->
                        notify (RuntimeEvent.Notice input)
                        Idle(not suspend)
                    | Error DispatchError.StaleRequest -> Idle true
                    | Error reason ->
                        reportDispatch session.id reason
                        Idle false

                let compaction =
                    if
                        Context.wantsCompaction settings.context maxOutput controls.compactRequested rejected estimated
                    then
                        store.CompactionRequest(
                            request,
                            request.conversation.Length - request.inputs.Length,
                            window,
                            settings.context.thresholdTokens,
                            settings.contentLimits
                        )
                    else
                        Ok None

                match compaction with
                | Error reason -> notice reason true
                | Ok candidate ->
                    match
                        Context.turnPlan
                            settings.context
                            maxOutput
                            controls.compactRequested
                            rejected
                            estimated
                            candidate.IsSome
                    with
                    | TurnPlan.Send -> Ready(request, cancel)
                    | TurnPlan.Compact -> Ready(candidate.Value, cancel)
                    | TurnPlan.FitPending ->
                        match Context.fitPendingWith anchor window maxOutput request inputs with
                        | Error reason -> notice reason true
                        | Ok fitted when fitted.inputs.IsEmpty -> Idle false
                        | Ok fitted -> Ready(fitted, cancel)
                    | TurnPlan.Unchanged ->
                        notice "Context unchanged: no complete history prefix is eligible for compaction." false
                    | TurnPlan.Refuse ->
                        notice
                            "The request cannot fit the context window without dropping input or splitting a tool round. Reduce the input or increase the configured context window."
                            true
        with
        | :? DispatchException as failure when failure.Error = DispatchError.StaleRequest -> Idle true
        | :? DispatchException as failure -> Failed failure.Error
        | :? StoreFailure -> reraise ()
        // boundary: Turn planning isolates unexpected composition failures as session dispatch errors.
        | failure -> Failed(DispatchError.Rejected failure.Message)

    let startTurn (session: Session) controls rejected cancellation =
        match planTurn session controls rejected with
        | Idle progressed -> progressed
        | Failed reason ->
            pauseForContext session.id (DispatchError.message reason)
            false
        | Ready(request, cancel) ->

            let claimed =
                match request.purpose with
                | ModelPurpose.Respond ->
                    store.BeginModelStep(
                        request,
                        settings.clock (),
                        expectedCancel = cancel,
                        preservesReplay = preservesReplay
                    )
                | ModelPurpose.Compact _ ->
                    store.BeginCompaction(
                        request,
                        settings.clock (),
                        expectedBinding = session.binding,
                        expectedCancel = cancel
                    )

            if Result.isOk claimed then
                dispatchProblems.Remove session.id |> ignore

            launch
                session.id
                (fun call observation token -> startModel call observation request token)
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

            match store.Goal sessionId |> Stored.corruptOnError with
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
    let advanceSession sessionId (snapshot: SessionDispatch) cancellation =

        let modelStillRunning =
            physical.Values
            |> Seq.exists (fun (call, work) ->
                call.session = sessionId
                && call.target = CallTarget.Model
                && not work.IsCompleted)

        if
            snapshot.modelInFlight
            || modelStillRunning
            || not (hasCapacity CallTarget.Model (CallResources.execution None))
            || snapshot.unobservedResults
        then
            false
        else if snapshot.usefulInput || snapshot.controls.compactRequested then
            let session =
                store.Session sessionId
                |> Stored.corruptOnError
                |> Option.defaultWith (fun () -> invalidOp "Session not found.")

            startTurn session snapshot.controls snapshot.contextRejected cancellation
        else
            prepareGoalWork sessionId

    member _.Wake() = wake ()

    member private _.RecoverCore() =
        if
            not running.IsEmpty
            || not childCleanups.IsEmpty
            || preparation.HasPending
            || (physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))
        then
            invalidOp "Recovery requires an Execution with no active work."

        store.AbandonRunning(settings.contentLimits, settings.clock ())
        |> Stored.corruptOnError

    member internal this.Recover() =
        use _owner = ownScheduler ()
        this.RecoverCore()

    member private _.Maintain(cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()

        for pair in running.ToArray() do
            if pair.Value.operation.Work.IsCompleted then
                collectResult pair.Value


        maintainChildCleanup cancellation

        store.AdvanceChildren(settings.contentLimits, settings.clock (), canClose = canCloseChild)
        |> Stored.corruptOnError
        |> ignore

        Volatile.Write(&completionNeedsScan, false)

        preparation.Prune()

        for pair in physical.ToArray() do
            let call, work = pair.Value

            if work.IsCompleted then
                physical.TryRemove pair.Key |> ignore
                observeLateFailure call work

        if settings.clock () >= retentionAt then
            let report =
                store.CleanHistory(defaultArg historyBytes Int64.MaxValue, 128)
                |> Stored.corruptOnError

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
            let more = report.removedContent >= 128 || (not report.budgetMet && not stalled)
            retentionAt <- Instant(now + (if more then 0L else 60_000L))

    member private _.StepSession(sessionId, cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()
        let snapshot = store.DispatchSnapshot sessionId |> Stored.corruptOnError
        cancelStoppedOperations sessionId

        // One admission per visit. A blocked operation does not consume a slot.
        if
            not (ControlState.permitsDispatch snapshot.controls)
            || childCleanups.ContainsKey sessionId
        then
            false
        elif dispatchReadyTools snapshot.tools cancellation then
            true
        else
            advanceSession sessionId snapshot cancellation

    member private this.StepCore(sessionId, cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()
        prepareSession sessionId
        this.Maintain cancellation
        let progressed = this.StepSession(sessionId, cancellation)
        publishSessionChanges [ sessionId ]
        progressed

    member internal this.Step(sessionId, cancellation: CancellationToken) =
        task {
            use _owner = ownScheduler ()
            return this.StepCore(sessionId, cancellation)
        }

    member internal this.RunUntilIdle(session, cancellation) =
        task {
            use _owner = ownScheduler ()
            use _changes = store.Changed.Subscribe(fun () -> wake ())
            let mutable active = true

            while active do
                let started = this.StepCore(session, cancellation)

                active <-
                    started
                    || preparation.Contains session
                    || childCleanups.ContainsKey session
                    || (running.Values |> Seq.exists (fun pending -> pending.call.session = session))

                if active then
                    do! pulse.WaitAsync cancellation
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
                        [ yield! store.SchedulingSessions() |> Stored.corruptOnError
                          yield! preparation.Sessions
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

                    publishSessionChanges sessions
                    progress.Pulse()

                    let after, through = store.ChildReportCursor
                    // Keep wake signals until the whole maintenance scan finishes.
                    // Local delivery can require several bounded batches.
                    if admittedInRound then
                        // Revisit Sessions to fill remaining capacity without favoring the first Session.
                        do! Task.Yield()
                    elif after >= through then
                        let (Instant now) = settings.clock ()

                        let delay =
                            let (Instant due) = retentionAt
                            int (min (int64 Int32.MaxValue) (max 0L (due - now)))

                        if delay = 0 then
                            do! Task.Yield()

                        let! _ = pulse.WaitAsync(delay, cancellation)
                        ()
            with
            | :? OperationCanceledException as failure when
                cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                ->
                ()
            // boundary: Scheduler loop captures primary failure so DrainCore runs before rethrowing combined faults.
            | failure -> schedulerFailure <- Some failure

            let mutable drainFailure: exn option = None

            try
                do! this.DrainCore(true)
            // boundary: Shutdown drain captures secondary failure so primary and cleanup faults report together.
            with failure ->
                drainFailure <- Some failure

            match schedulerFailure, drainFailure with
            | None, None -> ()
            | Some primary, Some cleanup -> raise (AggregateException(primary, cleanup))
            | Some failure, None
            | None, Some failure -> ExceptionDispatchInfo.Capture(failure).Throw()
        }

    member _.EstimateContext(sessionId) = preparation.Estimate sessionId

    member _.HistoryLimit = Volatile.Read(&historyLimit)

    /// Wait until immediately executable work and logical workers have settled.
    member _.WaitForIdle(cancellation: CancellationToken) =
        progress.WaitUntil((fun () -> if hasWork false then None else Some()), cancellation)

    member _.IsBusy = hasWork false

    /// Includes child reports and unfinished operations.
    member _.HasPendingWork = hasWork true

    member private _.DrainCore(shutdown) =
        task {
            let elapsed = Stopwatch.StartNew()
            let failures = ResizeArray<exn>()
            let active = running.Values |> Seq.toArray
            let closing = childCleanups.ToArray()

            let preparing = preparation.PendingTasks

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
                    // boundary: Task.WhenAll surfaces only one fault; inspect every task below to collect all failures.
                    | _ -> ()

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
                    store.SuspendExecution(settings.contentLimits, settings.clock ())
                    |> Stored.corruptOnError
                // boundary: Shutdown drain records suspension failure and continues cancelling owned operations.
                with failure ->
                    failures.Add failure

            let cancellations =
                Array.append
                    (active |> Array.map (fun pending -> pending.operation.Cancel()))
                    (closing |> Array.map (fun pair -> pair.Value.operation.Cancel()))

            do!
                wait (
                    Array.concat
                        [ active |> Array.map (fun pending -> pending.operation.Work :> Task)
                          preparing
                          closing |> Array.map (fun pair -> pair.Value.operation.Work :> Task)
                          cancellations ]
                )

            for pending in active do
                try
                    if pending.operation.Work.IsCompletedSuccessfully then
                        collectResult pending
                    elif not pending.operation.Work.IsCompleted then
                        let unknown =
                            problem
                                "Shutdown cleanup did not obtain an operation result. External effects are unknown; this operation will not be replayed."

                        let result =
                            match pending.call.target with
                            | CallTarget.Model -> ModelResult(CallOutcome.Indeterminate unknown, None)
                            | CallTarget.Tool _ -> ToolResult(CallOutcome.Indeterminate unknown, None)

                        collectOutcome pending result
                // boundary: Shutdown drain isolates per-call collection failure so remaining active calls still settle.
                with failure ->
                    failures.Add failure

            for pair in closing do
                try
                    if pair.Value.operation.Work.IsFaulted then
                        childCleanups.TryRemove pair.Key |> ignore
                        pair.Value.operation.Release None |> ignore
                    else
                        let outcome =
                            if pair.Value.operation.Work.IsCompletedSuccessfully then
                                pair.Value.operation.Work.Result
                            else
                                Error "Shutdown did not obtain a child cleanup result; owned resource state is unknown."

                        finishChildCleanup pair.Key pair.Value outcome
                // boundary: Shutdown drain isolates per-child cleanup failure so remaining children still settle.
                with failure ->
                    failures.Add failure

            // Completed wrapper tasks can still own adapter work after a cancellation or deadline.
            if shutdown then
                do! wait (physical.Values |> Seq.map snd |> Seq.toArray)
                lock callbacks (fun () -> callbacksOpen <- false)
                physical.Clear()

            try
                store.AdvanceChildren(settings.contentLimits, settings.clock (), canClose = canCloseChild)
                |> Stored.corruptOnError
                |> ignore

                Volatile.Write(&completionNeedsScan, false)
            // boundary: Shutdown drain records final child-advance failure and still throws aggregated shutdown faults.
            with failure ->
                failures.Add failure

            preparation.Clear()
            publishSessionChanges []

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
