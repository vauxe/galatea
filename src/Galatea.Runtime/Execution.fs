namespace Galatea.Runtime

open System
open System.Text
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open System.Collections.Generic
open Galatea.Core

type ModelAdapter =
    { adapter: string
      turn: AttemptContext -> TurnRequest -> CancellationToken -> Task<CallOutcome<TurnResponse>> }

type CompactionModel =
    { reasoningEffort: string option
      model: string
      windowTokens: int64
      adapter: ModelAdapter }

type ToolAdapter =
    { declaration: ToolDeclaration
      isAvailable: SessionBinding -> bool
      bind: CallId -> ToolRequest -> Result<string * ReplayPolicy * string option, string>
      reconcile: (AttemptContext -> ToolRequest -> CancellationToken -> Task<CallOutcome<AgentContent option>>) option
      execute: AttemptContext -> ToolRequest -> CancellationToken -> Task<CallOutcome<AgentContent option>> }

type ToolPublicationPolicy =
    { alwaysOffered: Set<string>
      discoveryTool: string option }

module ToolPublicationPolicy =
    let empty =
        { alwaysOffered = Set.empty
          discoveryTool = None }

module ToolAdapter =
    let writable (binding: SessionBinding) = not binding.writeScope.IsEmpty

    let available (binding: SessionBinding) (adapter: ToolAdapter) =
        (adapter.declaration.name = GoalTool.toolName
         || Set.contains adapter.declaration.name binding.tools)
        && adapter.isAvailable binding

    let offered policy hasGoal selection (binding: SessionBinding) (adapters: ToolAdapter list) =
        let declarations =
            adapters
            |> List.filter (fun tool -> available binding tool)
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
            declarations.Length > 32
            || declarations
               |> List.sumBy (fun tool ->
                   ExactText.utf8ByteLength tool.inputSchema
                   + int64 (Utf8.byteCount tool.description)) > 65_536L
            ->
            if declarations |> List.exists (fun tool -> policy.discoveryTool = Some tool.name) then
                declarations |> List.filter (fun tool -> mandatory tool.name)
            else
                invalidOp "This tool catalog requires a discovery adapter."
        | None -> declarations

    let binding fingerprint replayPolicy exclusionKey id call =
        exclusionKey id call |> Result.map (fun key -> fingerprint, replayPolicy, key)

    let bind id call adapter =
        try
            adapter.bind id call
        with _ ->
            Error "Tool binding could not be established."

    let matches (call: Call) tool adapter =
        bind call.id tool adapter = Ok(call.adapterFingerprint, call.replayPolicy, call.exclusionKey)

[<RequireQualifiedAccess>]
type RuntimeEvent =
    | SessionChanged of SessionId
    | CallChanged of Call * Attempt option * CallState
    | GoalChanged of SessionId * int64 * Goal
    | Delta of TextDelta
    | Problem of SessionId * string

type ExecutionSettings =
    { context: ContextPolicy
      contentLimits: ContentLimits
      model: SessionBinding -> ModelAdapter
      compactionModel: CompactionModel option
      tools: ToolAdapter list
      toolPublication: ToolPublicationPolicy
      prefix: Session -> AgentContent
      presentation: Session -> AgentContent option
      reply: Call -> Attempt -> AgentContent -> CancellationToken -> Task<CallOutcome<AgentContent option>>
      notify: RuntimeEvent -> unit
      clock: unit -> Instant
      attemptTimeout: TimeSpan
      inlineResultBytes: int64
      resultWindow: TimeSpan
      limits: ExecutionLimits }

module Content =
    let text limits value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.bind (fun text -> Ok(ContentPart.Text text))
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun part -> AgentContent.tryCreate limits [ part ] |> Result.mapError (sprintf "%A"))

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

type private RequestSources =
    { prefix: AgentContent
      presentation: AgentContent option }

type private RequestPreparation =
    { key: PreparationKey
      work: Task<Result<RequestSources, DispatchError>> }

type private PreparedEstimate = { key: PreparationKey; tokens: int64 }

type private AttemptResult =
    | ModelResult of CallOutcome<TurnResponse> * Task option
    | ToolResult of CallOutcome<AgentContent option> * Task option
    | ChildReplyResult of AgentContent

type private CommittedResult =
    { attempt: Attempt
      admitted: Call list }

type private RunningAttempt =
    { call: Call
      attempt: Attempt
      cancellation: CancellationTokenSource
      work: Task<AttemptResult>
      mutable committed: CommittedResult option }

type Execution(store: Store, settings: ExecutionSettings) =
    let require =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    let mutable schedulerOwner = 0
    let mutable completionNeedsScan = false
    let preparations = ConcurrentDictionary<SessionId, RequestPreparation>()
    let estimates = ConcurrentDictionary<SessionId, PreparedEstimate>()
    let running = ConcurrentDictionary<CallId, RunningAttempt>()
    let physical = ConcurrentDictionary<CallId, Call * Task>()
    let windowEnds = Dictionary<SessionId, int64>()
    let dispatchProblems = Dictionary<SessionId, string>()
    let pulse = new SemaphoreSlim(0, 1)

    let ownScheduler () =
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
          bind = fun _ _ -> Ok(GoalTool.fingerprint, ReplayPolicy.Repeatable, None)
          reconcile = None
          execute =
            fun _ _ _ ->
                Task.FromResult(
                    CallOutcome.Returned(Some(Content.text settings.contentLimits "Goal decision received." |> require))
                ) }

    let adapters = goalTool :: settings.tools

    let tools =
        adapters |> List.map (fun tool -> tool.declaration.name, tool) |> Map.ofList

    let modelFor (request: TurnRequest) =
        let selected =
            match request.purpose, settings.compactionModel with
            | ModelPurpose.Compact _, Some selected -> selected.adapter
            | _ -> settings.model request.binding

        selected

    do
        store.Configure settings.limits

        if tools.Count <> adapters.Length then
            invalidArg "settings" "Duplicate tool names."

        if
            settings.context.windowTokens <= settings.limits.maxOutputTokens
            || settings.context.thresholdTokens <= 0L
            || settings.context.thresholdTokens >= settings.context.windowTokens
            || settings.context.keepRecentTurns < 0
            || settings.context.summaryBytes <= 0L
        then
            invalidArg "settings" "Context limits are invalid."

        if settings.attemptTimeout <= TimeSpan.Zero then
            invalidArg "settings" "Attempt timeout must be positive."

        if
            settings.compactionModel
            |> Option.exists (fun selected ->
                String.IsNullOrWhiteSpace selected.model
                || selected.windowTokens <= settings.limits.maxOutputTokens)
        then
            invalidArg "settings" "The compaction model requires a name and room for input."

    let problem value =
        let body =
            match Content.text settings.contentLimits value with
            | Ok body -> body
            | Error _ -> Content.text settings.contentLimits "" |> require

        Problem.create body

    let notify value =
        try
            settings.notify value
        with _ ->
            ()

    let toolBinding id (call: ToolRequest) =
        match Map.tryFind call.name tools with
        | None -> Error "Tool adapter is unavailable."
        | Some adapter -> ToolAdapter.bind id call adapter

    let context (call: Call) (attempt: Attempt) emit =
        let (Instant now) = settings.clock ()

        let deadline =
            let ordinary = now + int64 settings.attemptTimeout.TotalMilliseconds

            if attempt.kind = AttemptKind.Reconcile || StoreRecords.isGoalNotice call then
                ordinary
            else
                [ store.Session call.session
                  |> require
                  |> Option.bind _.assignment
                  |> Option.bind (fun assignment -> assignment.brief.deadline)
                  store.GoalDeadline call.id |> require ]
                |> List.choose id
                |> List.fold (fun due (Instant limit) -> min due limit) ordinary

        { session = call.session
          binding = attempt.request |> Option.map _.binding |> Option.defaultValue call.binding
          callId = call.id
          attemptId = attempt.id
          kind = attempt.kind
          deadline = Instant deadline
          observeUsage = fun usage -> store.ObserveUsage(attempt.id, usage) |> require
          stream =
            fun delta ->
                if
                    delta.session = call.session
                    && delta.turn = call.id
                    && delta.attempt = attempt.id
                then
                    emit delta }

    let executeTool (call: Call) (attempt: Attempt) cancellation =
        task {
            let mutable physicalWork = None

            use timeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

            let context = context call attempt ignore
            let (Instant due) = context.deadline
            let (Instant now) = settings.clock ()
            timeout.CancelAfter(TimeSpan.FromMilliseconds(float (max 0L (due - now))))

            try
                let pending =
                    match call.target with
                    | CallTarget.Reply(body, _) -> settings.reply call attempt body timeout.Token
                    | CallTarget.Tool(tool, _) ->
                        match Map.tryFind tool.name tools with
                        | Some adapter when ToolAdapter.matches call tool adapter ->
                            let current =
                                store.Session call.session
                                |> require
                                |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                            if
                                attempt.kind = AttemptKind.Execute
                                && (not (
                                    ToolAdapter.available current.binding adapter
                                    && ToolAdapter.available call.binding adapter
                                ))
                            then
                                Task.FromResult(CallOutcome.Refused(problem "Session no longer grants this tool."))
                            elif attempt.kind = AttemptKind.Reconcile then
                                match adapter.reconcile with
                                | Some reconcile -> reconcile context tool timeout.Token
                                | None ->
                                    Task.FromResult(
                                        CallOutcome.Indeterminate(problem "Adapter has no reconciliation method.")
                                    )
                            else
                                adapter.execute context tool timeout.Token
                        | _ ->
                            Task.FromResult(
                                CallOutcome.Refused(problem "Tool binding no longer matches the admitted Call.")
                            )
                    | CallTarget.Model ->
                        Task.FromResult(
                            CallOutcome.Refused(problem "Model Calls are dispatched through the model adapter.")
                        )

                physicalWork <- Some(pending :> Task)
                let! outcome = pending.WaitAsync timeout.Token
                return outcome, physicalWork
            with failure ->
                return CallOutcome.Indeterminate(problem failure.Message), physicalWork
        }

    let executeModel (call: Call) (attempt: Attempt) request cancellation =
        task {
            let mutable physicalWork = None

            use timeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

            let streamGate = obj ()
            let mutable streaming = true
            let visibleReasoning = VisibleReasoningCapture(65_536)

            let context =
                context call attempt (fun delta ->
                    lock streamGate (fun () ->
                        if streaming && request.purpose = ModelPurpose.Respond then
                            if delta.reasoning then
                                visibleReasoning.Append delta.text

                            notify (RuntimeEvent.Delta delta)))

            let (Instant due) = context.deadline
            let (Instant now) = settings.clock ()
            timeout.CancelAfter(TimeSpan.FromMilliseconds(float (max 0L (due - now))))

            try
                try
                    let pending = (modelFor request).turn context request timeout.Token
                    physicalWork <- Some(pending :> Task)
                    let! outcome = pending.WaitAsync timeout.Token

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
                with failure ->
                    return CallOutcome.Indeterminate(problem failure.Message), physicalWork
            finally
                lock streamGate (fun () -> streaming <- false)
        }

    let composeRequest (session: Session) prefix =
        let inputs = store.PendingInputs session.id |> require

        let history, envelopes =
            store.Conversation(session.id, settings.contentLimits) |> require

        let goal = store.Goal session.id |> require |> Option.filter Goals.isOpen

        let declarations =
            ToolAdapter.offered
                settings.toolPublication
                goal.IsSome
                (store.ToolSelection session.id |> require)
                session.binding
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
                    sources.presentation,
                    expectedBinding = session.binding,
                    expectedCancelPosition = key.cancelPosition
                )
                |> Database.requireDispatch
            | None -> ()

            let request = composeRequest session sources.prefix

            estimates[session.id] <-
                { key = preparationKey session
                  tokens = Context.estimate request }

            Some(request, key.cancelPosition)
        | _ ->
            let work =
                Task.Run(fun () ->
                    try
                        Ok
                            { prefix = settings.prefix session
                              presentation =
                                if key.epoch.IsSome then
                                    settings.presentation session
                                else
                                    None }
                    with
                    | :? DispatchException as failure -> Error failure.Error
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

    let presentOutcome (call: Call) outcome =
        let present body =
            store.PresentContent(settings.contentLimits, settings.inlineResultBytes, body)
            |> require

        let presentProblem (value: Problem) =
            { value with
                detail = present value.detail }

        match outcome with
        | CallOutcome.Returned(Some body) ->
            let body =
                match call.target with
                | CallTarget.Tool(tool, _) when tool.name = "check" ->
                    // The receipt is Runtime evidence; only its details are model content.
                    let report = CheckResults.decode settings.contentLimits body

                    let receiptBytes =
                        match AgentContent.parts body with
                        | ContentPart.Text receipt :: _ -> ExactText.utf8ByteLength receipt
                        | _ -> 0L

                    let details =
                        store.PresentContent(
                            settings.contentLimits,
                            max 0L (settings.inlineResultBytes - receiptBytes),
                            report.details
                        )
                        |> require

                    CheckResults.content settings.contentLimits { report with details = details }
                | _ -> present body

            CallOutcome.Returned(Some body)
        | CallOutcome.Returned None -> outcome
        | CallOutcome.Refused value -> CallOutcome.Refused(presentProblem value)
        | CallOutcome.Failed value -> CallOutcome.Failed(presentProblem value)
        | CallOutcome.Indeterminate value -> CallOutcome.Indeterminate(presentProblem value)
        | CallOutcome.RetryAt(at, value) -> CallOutcome.RetryAt(at, presentProblem value)

    let runAttempt (call: Call) (attempt: Attempt) cancellation =
        task {
            match call.target with
            | CallTarget.Model ->
                let request =
                    attempt.request
                    |> Option.defaultWith (fun () -> invalidOp "Model request is missing.")

                let! outcome, physicalWork = executeModel call attempt request cancellation
                return ModelResult(outcome, physicalWork)
            | CallTarget.Reply(body, _) when (store.Session call.session |> require |> Option.bind _.assignment).IsSome ->
                return ChildReplyResult body
            | _ ->
                let! outcome, physicalWork = executeTool call attempt cancellation
                return ToolResult(outcome, physicalWork)
        }

    let commitResult (pending: RunningAttempt) result =
        let call, attempt = pending.call, pending.attempt
        let at = settings.clock ()

        match result with
        | ModelResult(outcome, _) ->
            match store.ExpireGoal(call.session, settings.contentLimits, at) |> require with
            | Some notice -> notify (RuntimeEvent.CallChanged(notice, None, CallState.Admitted))
            | None -> ()

            let request =
                attempt.request
                |> Option.defaultWith (fun () -> invalidOp "Model request is missing.")

            match request.purpose, outcome with
            | ModelPurpose.Compact _, _ ->
                { attempt =
                    store.CompleteCompaction(
                        settings.contentLimits,
                        min settings.context.summaryBytes (max 1L (settings.contentLimits.maxInlineUtf8Bytes - 512L)),
                        attempt.id,
                        outcome,
                        at
                    )
                    |> require
                  admitted = [] }
            | ModelPurpose.Respond, CallOutcome.Returned response ->
                let completed, admitted =
                    store.CommitTurn(settings.contentLimits, attempt.id, response, toolBinding, at)
                    |> require

                { attempt = completed
                  admitted = admitted }
            | _ ->
                let recorded =
                    match outcome with
                    | CallOutcome.Refused detail -> CallOutcome.Refused detail
                    | CallOutcome.Failed detail -> CallOutcome.Failed detail
                    | CallOutcome.RetryAt(at, detail) -> CallOutcome.RetryAt(at, detail)
                    | CallOutcome.Indeterminate detail -> CallOutcome.Indeterminate detail
                    | CallOutcome.Returned _ -> invalidOp "Unexpected model outcome."

                { attempt = store.FailTurn(attempt.id, recorded, at) |> require
                  admitted = [] }
        | ChildReplyResult body ->
            let completed =
                match store.CompleteChildReply(settings.contentLimits, attempt.id, body, at) with
                | Ok completed -> completed
                | Error detail ->
                    let (Instant now) = at

                    store.CompleteCall(
                        settings.contentLimits,
                        attempt.id,
                        CallOutcome.RetryAt(Instant(now + 1000L), problem detail),
                        at
                    )
                    |> require
                    |> fst

            { attempt = completed; admitted = [] }
        | ToolResult(outcome, _) ->
            let completed, _ =
                store.WithContentLock(fun () ->
                    store.CompleteCall(
                        settings.contentLimits,
                        attempt.id,
                        presentOutcome call outcome,
                        at,
                        goalBinding = toolBinding
                    )
                    |> require)

            { attempt = completed; admitted = [] }

    let finishResult (pending: RunningAttempt) (committed: CommittedResult) =
        let call = pending.call
        // Build the notifications before publishing any of them. A failed read can
        // retry this finish without replaying the already committed transaction.
        let currentState = state call

        let events =
            [ yield RuntimeEvent.CallChanged(call, Some committed.attempt, currentState)
              for admitted in committed.admitted do
                  yield RuntimeEvent.CallChanged(admitted, None, CallState.Admitted)

              match pending.attempt.request with
              | Some { purpose = ModelPurpose.Compact _ } when currentState = CallState.Blocked ->
                  yield
                      RuntimeEvent.Problem(
                          call.session,
                          "Compaction could not reduce the context. Change the input or context settings before resuming."
                      )
              | _ -> ()

              match call.target with
              | CallTarget.Tool(tool, _) when tool.name = GoalTool.toolName ->
                  match store.Goal call.session |> require with
                  | Some goal when
                      Goals.isOpen goal
                      || (store.Session call.session |> require |> Option.bind _.assignment).IsSome
                      ->
                      yield RuntimeEvent.GoalChanged(call.session, committed.attempt.position, goal)

                      if goal.noProgress >= settings.limits.maxGoalContinuations then
                          yield
                              RuntimeEvent.Problem(
                                  call.session,
                                  "Goal continuation paused because no new progress was recorded."
                              )
                  | _ -> ()
              | _ -> () ]

        match committed.attempt.request, committed.attempt.outcome, committed.attempt.completedAt with
        | Some { purpose = ModelPurpose.Respond }, Some(CallOutcome.Returned(AttemptOutput.Model _)), Some(Instant at) ->
            windowEnds[call.session] <- at + int64 settings.resultWindow.TotalMilliseconds
        | _ -> ()

        for event in events do
            notify event

    let collectResult (pending: RunningAttempt) =
        let result = pending.work.GetAwaiter().GetResult()

        let physicalWork =
            match result with
            | ModelResult(_, work)
            | ToolResult(_, work) -> work
            | ChildReplyResult _ -> None

        physicalWork
        |> Option.iter (fun work ->
            if not work.IsCompleted then
                physical[pending.call.id] <- pending.call, work
            elif work.IsFaulted then
                work.Exception |> ignore)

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
        pending.cancellation.Dispose()

    let start call attempt cancellation =
        notify (RuntimeEvent.CallChanged(call, Some attempt, CallState.Running))

        let cancel =
            CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

        let work =
            Task.Run<AttemptResult>((fun () -> runAttempt call attempt cancel.Token), CancellationToken.None)

        running[call.id] <-
            { call = call
              attempt = attempt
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

    let bindingMatches (call: Call) =
        match call.target with
        | CallTarget.Model ->
            store.LatestRequest call.id
            |> require
            // The Call records admission settings; a retry may select another model.
            |> Option.exists (fun request ->
                call.adapterFingerprint = (modelFor { request with binding = call.binding }).adapter)
        | CallTarget.Reply _ -> call.adapterFingerprint = "reply:v1"
        | CallTarget.Tool(tool, _) -> tools |> Map.tryFind tool.name |> Option.exists (ToolAdapter.matches call tool)

    let physicallyEligible (call: Call) =
        physical.Values
        |> Seq.forall (fun (other, work) ->
            work.IsCompleted
            || (other.id <> call.id
                && (call.exclusionKey.IsNone || call.exclusionKey <> other.exclusionKey)))

    let hasCapacity target =
        let occupied =
            seq {
                yield! running.Values |> Seq.map _.call

                yield!
                    physical.Values
                    |> Seq.choose (fun (call, work) -> if work.IsCompleted then None else Some call)
            }
            |> Seq.distinctBy _.id
            |> Seq.toArray

        occupied.Length < settings.limits.maxRunningCalls
        && (target <> CallTarget.Model
            || (occupied
                |> Array.filter (fun call -> call.target = CallTarget.Model)
                |> Array.length) < settings.limits.maxProviderTurns)

    let reconciliationCalls session =
        store.ReconciliationCalls(?session = session)
        |> require
        |> List.filter (fun call ->
            match call.target with
            | CallTarget.Tool(tool, _) ->
                tools
                |> Map.tryFind tool.name
                |> Option.exists (fun adapter -> adapter.reconcile.IsSome && ToolAdapter.matches call tool adapter)
            | _ -> false)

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
        match
            store.ExpireGoal(sessionId, settings.contentLimits, settings.clock ())
            |> require
        with
        | Some call -> notify (RuntimeEvent.CallChanged(call, None, CallState.Admitted))
        | None -> ()

        store.DeliverDueTimers(sessionId, settings.clock ()) |> require |> ignore

    member _.Wake() = wake ()

    member private _.RecoverCore() =
        if
            not running.IsEmpty
            || not preparations.IsEmpty
            || (physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))
        then
            invalidOp "Recovery requires an Execution with no active work."

        store.AbandonRunning(settings.contentLimits, settings.clock ()) |> require

        for call, state in store.ActiveCalls() |> require do
            if state = "blocked" && bindingMatches call then
                store.ReopenRepeatable(call.id, call.adapterFingerprint) |> require

    member internal this.Recover() =
        use _owner = ownScheduler ()
        this.RecoverCore()

    member private _.Maintain(cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()

        for pair in running.ToArray() do
            if pair.Value.work.IsCompleted then
                collectResult pair.Value

        store.AdvanceChildren(settings.contentLimits, settings.clock (), toolBinding)
        |> require
        |> ignore

        Volatile.Write(&completionNeedsScan, false)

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
                        || controls.budgetPaused
                        || preparationKey session <> pair.Value.key
                        || (not controls.compactRequested
                            && not (store.HasUsefulInput session.id |> require)
                            && (store.ActiveCalls(session = session.id)
                                |> require
                                |> List.forall (fun (call, state) ->
                                    call.target <> CallTarget.Model || state <> "admitted")))
                    then
                        preparations.TryRemove pair.Key |> ignore
                | None -> preparations.TryRemove pair.Key |> ignore

        for pair in physical.ToArray() do
            let _, work = pair.Value

            if work.IsCompleted then
                if work.IsFaulted then
                    work.Exception |> ignore

                physical.TryRemove pair.Key |> ignore

    member private _.StepSession(sessionId, cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()

        let started =
            let controls = store.Controls sessionId |> require

            for pending in running.Values do
                let call, cancel = pending.call, pending.cancellation

                if
                    call.session = sessionId
                    && call.target = CallTarget.Model
                    && (store.CallCancelled call.id |> require)
                then
                    cancel.Cancel()

            let mutable started = false

            for call in reconciliationCalls (Some sessionId) do
                if hasCapacity call.target && physicallyEligible call then
                    match store.ClaimReconciliation(call.id, call.adapterFingerprint, settings.clock ()) with
                    | Ok(call, attempt) ->
                        start call attempt cancellation
                        started <- true
                    | Error _ -> ()

            for call in store.EligibleCalls(sessionId, settings.clock ()) |> require do
                if
                    StoreRecords.isGoalNotice call
                    && hasCapacity call.target
                    && physicallyEligible call
                    && (store.CanDeliverReply call.session |> require)
                then
                    match store.ClaimCallForDispatch(settings.contentLimits, call.id, settings.clock ()) with
                    | Ok(call, attempt) ->
                        start call attempt cancellation
                        started <- true
                    | Error reason -> reportDispatch sessionId reason

            if not controls.ended && not controls.paused && not controls.budgetPaused then
                let (Instant now) = settings.clock ()

                for call in store.EligibleCalls(sessionId, Instant now) |> require do
                    if not (bindingMatches call) then
                        store.BlockBinding call.id |> require

                        notify (
                            RuntimeEvent.Problem(
                                sessionId,
                                "Recorded adapter fingerprint does not match the loaded adapter."
                            )
                        )
                    elif
                        hasCapacity call.target
                        && physicallyEligible call
                        && (match call.target with
                            | CallTarget.Reply _ -> store.CanDeliverReply call.session |> require
                            | _ -> true)
                    then
                        let prepared =
                            try
                                if call.target = CallTarget.Model then
                                    match store.LatestRequest call.id |> require with
                                    | Some({ purpose = ModelPurpose.Compact _ } as original) ->
                                        let session = store.Session call.session |> require |> Option.get

                                        let binding =
                                            match original.purpose, settings.compactionModel with
                                            | ModelPurpose.Compact _, Some selected ->
                                                { session.binding with
                                                    model = selected.model
                                                    reasoningEffort = selected.reasoningEffort }
                                            | _ -> session.binding

                                        Some(Some({ original with binding = binding }, session.binding, None))
                                    | _ ->
                                        let session = store.Session call.session |> require |> Option.get

                                        match tryMakeRequest session with
                                        | None ->
                                            started <- true
                                            None
                                        | Some(request, cancelPosition) ->
                                            if
                                                Context.estimate request + settings.limits.maxOutputTokens > settings.context.windowTokens
                                            then
                                                store.WaitForContext call.id |> require
                                                None
                                            else
                                                Some(Some(request, session.binding, Some cancelPosition))
                                else
                                    Some None
                            with
                            | :? DispatchException as failure when failure.Error = DispatchError.StaleRequest ->
                                started <- true
                                None
                            | failure ->
                                store.PauseContext(settings.contentLimits, sessionId, failure.Message)
                                |> require

                                reportDispatch sessionId (DispatchError.Rejected failure.Message)
                                None

                        match prepared with
                        | None -> ()
                        | Some retryRequest ->
                            match
                                store.ClaimCallForDispatch(
                                    settings.contentLimits,
                                    call.id,
                                    settings.clock (),
                                    ?retryRequest = (retryRequest |> Option.map (fun (request, _, _) -> request)),
                                    ?expectedBinding = (retryRequest |> Option.map (fun (_, binding, _) -> binding)),
                                    ?expectedCancelPosition =
                                        (retryRequest |> Option.bind (fun (_, _, position) -> position))
                                )
                            with
                            | Ok(call, attempt) ->
                                start call attempt cancellation
                                started <- true
                            | Error DispatchError.StaleRequest -> started <- true
                            | Error reason -> reportDispatch sessionId reason

                let waitingForContext = store.WaitingForContext sessionId |> require

                let activeModel =
                    store.ActiveCalls(session = sessionId)
                    |> require
                    |> List.exists (fun (call, _) ->
                        call.target = CallTarget.Model && Some call.id <> waitingForContext)

                if
                    not activeModel
                    && (physical.Values
                        |> Seq.forall (fun (call, work) ->
                            call.session <> sessionId || call.target <> CallTarget.Model || work.IsCompleted))
                    && hasCapacity CallTarget.Model
                then
                    let useful = store.HasUsefulInput sessionId |> require

                    let windowExpired =
                        match windowEnds.TryGetValue sessionId with
                        | true, due when now < due -> false
                        | true, _ ->
                            windowEnds.Remove sessionId |> ignore
                            true
                        | _ -> true

                    if useful || windowExpired then
                        store.PendingResults(settings.contentLimits, sessionId) |> require

                    if useful || controls.compactRequested then
                        let session =
                            store.Session sessionId
                            |> require
                            |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                        let prepared =
                            try
                                match tryMakeRequest session with
                                | None ->
                                    started <- true
                                    Ok None
                                | Some(request, cancelPosition) ->
                                    let estimated = Context.estimate request
                                    let rejected = waitingForContext.IsSome

                                    if
                                        controls.compactRequested
                                        || rejected
                                        || estimated > settings.context.thresholdTokens
                                        || estimated + settings.limits.maxOutputTokens > settings.context.windowTokens
                                    then
                                        match
                                            store.CompactionRequest(
                                                request,
                                                request.conversation.Length - request.inputs.Length,
                                                (settings.compactionModel
                                                 |> Option.map _.windowTokens
                                                 |> Option.defaultValue settings.context.windowTokens),
                                                settings.context.keepRecentTurns,
                                                settings.contentLimits
                                            )
                                            |> require
                                        with
                                        | Some compact ->
                                            let compact =
                                                match settings.compactionModel with
                                                | Some selected ->
                                                    { compact with
                                                        binding =
                                                            { compact.binding with
                                                                model = selected.model
                                                                reasoningEffort = selected.reasoningEffort } }
                                                | None -> compact

                                            Ok(Some(compact, cancelPosition))
                                        | None when
                                            not rejected
                                            && not controls.compactRequested
                                            && estimated + settings.limits.maxOutputTokens
                                               <= settings.context.windowTokens
                                            ->
                                            Ok(Some(request, cancelPosition))
                                        | None when not rejected && not controls.compactRequested ->
                                            let included = Set.ofList request.inputs

                                            let pending =
                                                store.PendingInputs sessionId
                                                |> require
                                                |> List.filter (fun input -> Set.contains input.id included)

                                            match
                                                Context.fitPending
                                                    settings.context.windowTokens
                                                    settings.limits.maxOutputTokens
                                                    request
                                                    pending
                                            with
                                            | Error reason -> Error(DispatchError.Rejected reason)
                                            | Ok(fitted, refused) ->
                                                for input in refused do
                                                    store.RefuseContextInput(settings.contentLimits, input.id)
                                                    |> require
                                                    |> Option.iter (fun detail ->
                                                        notify (RuntimeEvent.Problem(sessionId, detail)))
                                                // Schedule the durable refusal replies even if every input
                                                // was rejected and no model request remains.
                                                if not refused.IsEmpty then
                                                    started <- true

                                                if fitted.inputs.IsEmpty then
                                                    Ok None
                                                else
                                                    Ok(Some(fitted, cancelPosition))
                                        | None ->
                                            Error(
                                                DispatchError.Rejected
                                                    "The request cannot fit the context window without dropping input or splitting a tool round. Reduce the input or increase the configured context window."
                                            )
                                    else
                                        Ok(Some(request, cancelPosition))
                            with
                            | :? DispatchException as failure -> Error failure.Error
                            | failure -> Error(DispatchError.Rejected failure.Message)

                        match prepared with
                        | Error DispatchError.StaleRequest -> started <- true
                        | Error reason ->
                            store.PauseContext(settings.contentLimits, sessionId, DispatchError.message reason)
                            |> require

                            reportDispatch sessionId reason
                        | Ok None -> ()
                        | Ok(Some(request, cancelPosition)) ->
                            let claimed =
                                match request.purpose with
                                | ModelPurpose.Respond ->
                                    store.ClaimTurnForDispatch(
                                        request,
                                        (modelFor request).adapter,
                                        settings.clock (),
                                        expectedCancelPosition = cancelPosition
                                    )
                                | ModelPurpose.Compact _ ->
                                    store.ClaimCompactionForDispatch(
                                        request,
                                        (modelFor request).adapter,
                                        settings.clock (),
                                        expectedBinding = session.binding,
                                        expectedCancelPosition = cancelPosition
                                    )

                            match claimed with
                            | Ok(call, attempt) ->
                                dispatchProblems.Remove sessionId |> ignore
                                start call attempt cancellation
                                started <- true
                            | Error DispatchError.StaleRequest ->
                                // Nothing was dispatched. Retry composition from committed settings.
                                started <- true
                            | Error reason -> reportDispatch sessionId reason
                    else
                        match store.PrepareGoalWork(sessionId, settings.contentLimits) with
                        | Error reason -> reportDispatch sessionId (DispatchError.Rejected reason)
                        | Ok None -> ()
                        | Ok(Some _) ->
                            started <- true
                            notify (RuntimeEvent.SessionChanged sessionId)

                            match store.Goal sessionId |> require with
                            | Some goal when goal.noProgress >= settings.limits.maxGoalContinuations ->
                                notify (
                                    RuntimeEvent.Problem(
                                        sessionId,
                                        "Goal continuation paused because no new progress was recorded."
                                    )
                                )
                            | _ -> ()

            started

        notify (RuntimeEvent.SessionChanged sessionId)
        started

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
                    || (running.Values |> Seq.exists (fun pending -> pending.call.session = session))

                if active then
                    let! _ = pulse.WaitAsync(20, cancellation)
                    ()
        }

    member this.Run(cancellation: CancellationToken) =
        task {
            use _owner = ownScheduler ()
            // A rejected recovery must not drain work owned by an earlier test driver.
            this.RecoverCore()
            let mutable schedulerFailure: exn option = None

            try
                while not cancellation.IsCancellationRequested do
                    let sessions =
                        [ yield! store.Sessions() |> require |> List.map _.id
                          yield! store.ActiveCalls() |> require |> List.map (fun (call, _) -> call.session)
                          yield! running.Values |> Seq.map (fun pending -> pending.call.session)
                          yield! physical.Values |> Seq.map (fun (call, _) -> call.session) ]
                        |> List.distinct

                    for session in sessions do
                        prepareSession session

                    this.Maintain cancellation

                    for session in sessions do
                        this.StepSession(session, cancellation) |> ignore

                    let! _ = pulse.WaitAsync(20, cancellation)
                    ()
            with
            | :? OperationCanceledException as failure when
                cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                ->
                ()
            | failure -> schedulerFailure <- Some failure

            let mutable drainFailure: exn option = None

            try
                do! this.DrainCore()
            with failure ->
                drainFailure <- Some failure

            match schedulerFailure, drainFailure with
            | None, None -> ()
            | Some primary, Some cleanup -> raise (AggregateException(primary, cleanup))
            | Some failure, None
            | None, Some failure -> ExceptionDispatchInfo.Capture(failure).Throw()
        }

    member _.EstimateContext(sessionId) =
        // This query never takes scheduler ownership or reads instruction/notes files.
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
            with _ ->
                None
        | _ -> None

    member _.IsBusy =
        Volatile.Read(&completionNeedsScan)
        || not preparations.IsEmpty
        || not running.IsEmpty
        || (store.Sessions()
            |> require
            |> List.exists (fun session ->
                let state = store.SessionState session.id |> require
                let controls = store.Controls session.id |> require

                (store.EligibleCalls(session.id, settings.clock ())
                 |> require
                 |> List.exists (fun call ->
                     StoreRecords.isGoalNotice call && (store.CanDeliverReply session.id |> require)))
                || state = "runnable"
                || state = "running"
                || (not controls.paused
                    && not controls.budgetPaused
                    && not controls.ended
                    && ((store.HasGoalWork session.id |> require)
                        || (store.ActiveCalls(session = session.id)
                            |> require
                            |> List.exists (fun (_, state) -> state = "admitted"))))))
        || Volatile.Read(&completionNeedsScan)
        || not preparations.IsEmpty
        || not running.IsEmpty

    /// Work that can progress without another client request, including future retries,
    /// deadlines, and deferred completions. This also covers startup before the first scan.
    member this.HasPendingWork =
        Volatile.Read(&completionNeedsScan)
        || not preparations.IsEmpty
        || not running.IsEmpty
        || (physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))
        || (store.HasPendingTimer() |> require)
        || (store.Sessions()
            |> require
            |> List.exists (fun session ->
                store.Goal session.id
                |> require
                |> Option.exists (fun goal -> Goals.isOpen goal && goal.definition.deadline.IsSome)))
        || not (reconciliationCalls None).IsEmpty
        || (store.ActiveCalls()
            |> require
            |> List.exists (fun (call, state) ->
                if state = "running" then
                    true
                elif state = "admitted" && not (store.CallCancelled call.id |> require) then
                    let controls = store.Controls call.session |> require

                    (StoreRecords.isGoalNotice call
                     && (store.CanDeliverReply call.session |> require))
                    || (not controls.ended
                        && not controls.paused
                        && not controls.budgetPaused
                        && (match call.target with
                            | CallTarget.Reply _ -> store.CanDeliverReply call.session |> require
                            | _ -> true))
                else
                    false))
        || (store.HasPendingChildReport(settings.clock ()) |> require)
        || this.IsBusy
        || (physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))

    member private _.DrainCore() =
        task {
            let active = running.Values |> Seq.toArray
            let preparing = preparations.Values |> Seq.map _.work |> Seq.toArray
            let failures = ResizeArray<exn>()

            let cancellationFailures =
                active
                |> Array.choose (fun pending ->
                    try
                        pending.cancellation.Cancel()
                        None
                    with failure ->
                        Some(Task.FromException failure))

            let joined =
                Array.concat
                    [ active |> Array.map (fun pending -> pending.work :> Task)
                      preparing |> Array.map (fun work -> work :> Task)
                      cancellationFailures ]
                |> Task.WhenAll

            try
                do! joined
            with failure ->
                match joined.Exception |> Option.ofObj with
                | None -> failures.Add failure
                | Some aggregate -> failures.AddRange aggregate.InnerExceptions

            for pending in active do
                try
                    collectResult pending
                with failure ->
                    failures.Add failure

            try
                store.AdvanceChildren(settings.contentLimits, settings.clock (), toolBinding)
                |> require
                |> ignore

                Volatile.Write(&completionNeedsScan, false)
            with failure ->
                failures.Add failure

            preparations.Clear()

            if failures.Count > 0 then
                raise (AggregateException(failures))
        }

    member internal this.Drain() =
        task {
            use _owner = ownScheduler ()
            do! this.DrainCore()
        }
