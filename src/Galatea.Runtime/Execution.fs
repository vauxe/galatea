namespace Galatea.Runtime

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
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

module ToolAdapter =
    let writable (binding: SessionBinding) = not binding.writeScope.IsEmpty

    let available (binding: SessionBinding) (adapter: ToolAdapter) =
        Set.contains adapter.declaration.name binding.tools
        && adapter.isAvailable binding

    let offered selection (binding: SessionBinding) (adapters: ToolAdapter list) =
        let declarations =
            adapters
            |> List.filter (fun tool -> available binding tool)
            |> List.map _.declaration

        let mandatory name =
            List.contains name [ "status"; "recall"; "open"; "tools" ]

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
            if declarations |> List.exists (fun tool -> tool.name = "tools") then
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

type Execution(store: Store, settings: ExecutionSettings) =
    let require =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    let transitionGate = obj ()
    let mutable completionNeedsScan = false
    let running = ConcurrentDictionary<CallId, Call * CancellationTokenSource * Task>()
    let physical = ConcurrentDictionary<CallId, Call * Task>()
    let windowEnds = ConcurrentDictionary<SessionId, int64>()
    let dispatchProblems = ConcurrentDictionary<SessionId, string>()
    let pulse = new SemaphoreSlim(0, 1)

    let wake () =
        try
            pulse.Release() |> ignore
        with :? SemaphoreFullException ->
            ()

    let tools =
        settings.tools
        |> List.map (fun tool -> tool.declaration.name, tool)
        |> Map.ofList

    let modelFor (request: TurnRequest) =
        let selected =
            match request.purpose, settings.compactionModel with
            | ModelPurpose.Compact _, Some selected -> selected.adapter
            | _ -> settings.model request.binding

        match request.purpose with
        | ModelPurpose.Assess _ ->
            { selected with
                adapter = selected.adapter + ":goal-policy:1" }
        | _ -> selected

    do
        store.Configure settings.limits

        if tools.Count <> settings.tools.Length then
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

                physical[call.id] <- call, pending
                return! pending.WaitAsync timeout.Token
            with failure ->
                return CallOutcome.Indeterminate(problem failure.Message)
        }

    let executeModel (call: Call) (attempt: Attempt) request cancellation =
        task {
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
                    physical[call.id] <- call, pending
                    let! outcome = pending.WaitAsync timeout.Token

                    let summary =
                        lock streamGate (fun () ->
                            streaming <- false
                            visibleReasoning.Snapshot())

                    return
                        match outcome with
                        | CallOutcome.Returned response when summary.Length > 0 ->
                            CallOutcome.Returned
                                { response with
                                    visibleReasoning = Some summary }
                        | _ -> outcome
                with failure ->
                    return CallOutcome.Indeterminate(problem failure.Message)
            finally
                lock streamGate (fun () -> streaming <- false)
        }

    let composeRequest (session: Session) =
        let inputs = store.PendingInputs session.id |> require

        let history, envelopes =
            store.Conversation(session.id, settings.contentLimits) |> require

        let prefix = settings.prefix session

        let declarations =
            ToolAdapter.offered (store.ToolSelection session.id |> require) session.binding settings.tools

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

    let makeRequest (session: Session) =
        match store.PresentationEpoch session.id |> require with
        | Some epoch ->
            store.RecordPresentation(
                settings.contentLimits,
                session.id,
                epoch,
                settings.presentation session,
                expectedBinding = session.binding
            )
            |> require
        | None -> ()

        composeRequest session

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

                let! outcome = executeModel call attempt request cancellation

                lock transitionGate (fun () ->
                    match
                        store.ExpireGoal(call.session, settings.contentLimits, settings.clock ())
                        |> require
                    with
                    | Some notice -> notify (RuntimeEvent.CallChanged(notice, None, CallState.Admitted))
                    | None -> ()

                    match request.purpose, outcome with
                    | ModelPurpose.Assess _, CallOutcome.Returned response ->
                        let completed, goal, replies =
                            store.CompleteAssessment(
                                settings.contentLimits,
                                attempt.id,
                                response,
                                toolBinding,
                                settings.clock ()
                            )
                            |> require

                        notify (RuntimeEvent.CallChanged(call, Some completed, state call))

                        for reply in replies do
                            notify (RuntimeEvent.CallChanged(reply, None, CallState.Admitted))

                        match goal with
                        | Some goal when
                            Goals.isOpen goal
                            || (store.Session call.session |> require |> Option.bind _.assignment).IsSome
                            ->
                            notify (RuntimeEvent.GoalChanged(call.session, completed.position, goal))
                        | _ -> ()

                        match goal with
                        | Some goal when goal.noProgress >= settings.limits.maxGoalContinuations ->
                            notify (
                                RuntimeEvent.Problem(
                                    call.session,
                                    "Goal continuation paused because no new progress was recorded. Resume permits another bounded run."
                                )
                            )
                        | _ -> ()
                    | ModelPurpose.Compact _, _ ->
                        let completed =
                            store.CompleteCompaction(
                                settings.contentLimits,
                                min
                                    settings.context.summaryBytes
                                    (max 1L (settings.contentLimits.maxInlineUtf8Bytes - 512L)),
                                attempt.id,
                                outcome,
                                settings.clock ()
                            )
                            |> require

                        notify (RuntimeEvent.CallChanged(call, Some completed, state call))

                        if state call = CallState.Blocked then
                            notify (
                                RuntimeEvent.Problem(
                                    call.session,
                                    "Compaction could not reduce the context. Change the input or context settings before resuming."
                                )
                            )
                    | ModelPurpose.Respond, CallOutcome.Returned response ->
                        let completed, admitted =
                            store.CommitTurn(
                                settings.contentLimits,
                                attempt.id,
                                response,
                                toolBinding,
                                settings.clock ()
                            )
                            |> require

                        let (Instant now) = settings.clock ()
                        windowEnds[call.session] <- now + int64 settings.resultWindow.TotalMilliseconds
                        notify (RuntimeEvent.CallChanged(call, Some completed, state call))

                        for child in admitted do
                            notify (RuntimeEvent.CallChanged(child, None, CallState.Admitted))
                    | _ ->
                        let recorded =
                            match outcome with
                            | CallOutcome.Refused detail -> CallOutcome.Refused detail
                            | CallOutcome.Failed detail -> CallOutcome.Failed detail
                            | CallOutcome.RetryAt(at, detail) -> CallOutcome.RetryAt(at, detail)
                            | CallOutcome.Indeterminate detail -> CallOutcome.Indeterminate detail
                            | CallOutcome.Returned _ -> invalidOp "Unexpected model outcome."

                        let completed = store.FailTurn(attempt.id, recorded, settings.clock ()) |> require
                        notify (RuntimeEvent.CallChanged(call, Some completed, state call)))
            | CallTarget.Reply(body, _) when (store.Session call.session |> require |> Option.bind _.assignment).IsSome ->
                lock transitionGate (fun () ->
                    let completed =
                        match
                            store.CompleteChildReply(settings.contentLimits, attempt.id, body, settings.clock ())
                        with
                        | Ok completed -> completed
                        | Error detail ->
                            let (Instant now) = settings.clock ()

                            store.CompleteCall(
                                settings.contentLimits,
                                attempt.id,
                                CallOutcome.RetryAt(Instant(now + 1000L), problem detail),
                                settings.clock ()
                            )
                            |> require
                            |> fst

                    notify (RuntimeEvent.CallChanged(call, Some completed, state call)))
            | _ ->
                let! outcome = executeTool call attempt cancellation

                lock transitionGate (fun () ->
                    let completed, _ =
                        store.WithContentLock(fun () ->
                            let outcome = presentOutcome call outcome

                            store.CompleteCall(settings.contentLimits, attempt.id, outcome, settings.clock ())
                            |> require)

                    notify (RuntimeEvent.CallChanged(call, Some completed, state call)))

            // A completion can make a child report ready after this scheduler pass
            // already checked reports. Keep the host alive until the next scan.
            lock transitionGate (fun () -> completionNeedsScan <- true)
            wake ()
        }

    let start call attempt cancellation =
        notify (RuntimeEvent.CallChanged(call, Some attempt, CallState.Running))

        let cancel =
            CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)
        // Schedule after committing the Attempt. The scheduler itself is the sole dispatcher.
        let work =
            Task.Run((fun () -> runAttempt call attempt cancel.Token :> Task), CancellationToken.None)

        running[call.id] <- call, cancel, work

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

    let reportDispatch session error =
        if error = "Token budget cannot cover the next Attempt." then
            store.PauseBudget session |> require

        match dispatchProblems.TryGetValue session with
        | true, previous when previous = error -> ()
        | _ ->
            dispatchProblems[session] <- error
            notify (RuntimeEvent.Problem(session, error))

    member _.Wake() = wake ()

    member _.Recover() =
        store.AbandonRunning(settings.contentLimits, settings.clock ()) |> require

        for call, state in store.ActiveCalls() |> require do
            if state = "blocked" && bindingMatches call then
                store.ReopenRepeatable(call.id, call.adapterFingerprint) |> require

    member _.Step(sessionId, cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            lock transitionGate (fun () ->
                match
                    store.ExpireGoal(sessionId, settings.contentLimits, settings.clock ())
                    |> require
                with
                | Some call -> notify (RuntimeEvent.CallChanged(call, None, CallState.Admitted))
                | None -> ()

                store.RetireObsoleteAssessments sessionId |> require

                store.AdvanceChildren(settings.contentLimits, settings.clock (), toolBinding)
                |> require
                |> ignore

                store.DeliverDueTimers(sessionId, settings.clock ()) |> require |> ignore
                completionNeedsScan <- false)

            for pair in running.ToArray() do
                let _, cancel, work = pair.Value

                if work.IsCompleted then
                    running.TryRemove pair.Key |> ignore
                    cancel.Dispose()
                    do! work

            for pair in physical.ToArray() do
                let _, work = pair.Value

                if work.IsCompleted then
                    if work.IsFaulted then
                        work.Exception |> ignore

                    physical.TryRemove pair.Key |> ignore

            let started =
                lock transitionGate (fun () ->
                    let controls = store.Controls sessionId |> require

                    for call, cancel, _ in running.Values do
                        if
                            call.session = sessionId
                            && call.target = CallTarget.Model
                            && (store.CallCancelled call.id |> require)
                        then
                            cancel.Cancel()

                    let mutable started = false

                    for call, state in store.ActiveCalls() |> require do
                        if
                            call.session = sessionId
                            && state = "blocked"
                            && running.Count < settings.limits.maxRunningCalls
                            && physical.Count < settings.limits.maxRunningCalls
                            && physicallyEligible call
                        then
                            match call.target with
                            | CallTarget.Tool(tool, _) ->
                                match Map.tryFind tool.name tools with
                                | Some adapter when adapter.reconcile.IsSome && ToolAdapter.matches call tool adapter ->
                                    match
                                        store.ClaimReconciliation(call.id, call.adapterFingerprint, settings.clock ())
                                    with
                                    | Ok(call, attempt) ->
                                        start call attempt cancellation
                                        started <- true
                                    | Error _ -> ()
                                | _ -> ()
                            | _ -> ()

                    for call in store.EligibleCalls(sessionId, settings.clock ()) |> require do
                        if
                            StoreRecords.isGoalNotice call
                            && running.Count < settings.limits.maxRunningCalls
                            && physical.Count < settings.limits.maxRunningCalls
                            && physicallyEligible call
                            && (store.CanDeliverReply call.session |> require)
                        then
                            match store.ClaimCall(settings.contentLimits, call.id, settings.clock ()) with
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
                                running.Count < settings.limits.maxRunningCalls
                                && physical.Count < settings.limits.maxRunningCalls
                                && physicallyEligible call
                                && (match call.target with
                                    | CallTarget.Reply _ -> store.CanDeliverReply call.session |> require
                                    | _ -> true)
                            then
                                let prepared =
                                    try
                                        if call.target = CallTarget.Model then
                                            match store.LatestRequest call.id |> require with
                                            | Some({ purpose = ModelPurpose.Compact _ } as original)
                                            | Some({ purpose = ModelPurpose.Assess _ } as original) ->
                                                let session = store.Session call.session |> require |> Option.get

                                                let binding =
                                                    match original.purpose, settings.compactionModel with
                                                    | ModelPurpose.Compact _, Some selected ->
                                                        { session.binding with
                                                            model = selected.model
                                                            reasoningEffort = selected.reasoningEffort }
                                                    | _ -> session.binding

                                                Some(Some({ original with binding = binding }, session.binding))
                                            | _ ->
                                                let session = store.Session call.session |> require |> Option.get

                                                let request = makeRequest session

                                                if
                                                    Context.estimate request + settings.limits.maxOutputTokens > settings.context.windowTokens
                                                then
                                                    store.WaitForContext call.id |> require
                                                    None
                                                else
                                                    Some(Some(request, session.binding))
                                        else
                                            Some None
                                    with
                                    | failure when failure.Message = StoreRecords.staleRequest ->
                                        started <- true
                                        None
                                    | failure ->
                                        store.PauseContext(settings.contentLimits, sessionId, failure.Message)
                                        |> require

                                        reportDispatch sessionId failure.Message
                                        None

                                match prepared with
                                | None -> ()
                                | Some retryRequest ->
                                    match
                                        store.ClaimCall(
                                            settings.contentLimits,
                                            call.id,
                                            settings.clock (),
                                            ?retryRequest = (retryRequest |> Option.map fst),
                                            ?expectedBinding = (retryRequest |> Option.map snd)
                                        )
                                    with
                                    | Ok(call, attempt) ->
                                        start call attempt cancellation
                                        started <- true
                                    | Error reason when reason = StoreRecords.staleRequest -> started <- true
                                    | Error reason -> reportDispatch sessionId reason

                        let waitingForContext = store.WaitingForContext sessionId |> require

                        let activeModel =
                            store.ActiveCalls()
                            |> require
                            |> List.exists (fun (call, state) ->
                                call.session = sessionId
                                && call.target = CallTarget.Model
                                && state <> "settled"
                                && Some call.id <> waitingForContext)

                        if
                            not activeModel
                            && (physical.Values
                                |> Seq.forall (fun (call, work) ->
                                    call.session <> sessionId || call.target <> CallTarget.Model || work.IsCompleted))
                            && running.Count < settings.limits.maxRunningCalls
                            && physical.Count < settings.limits.maxRunningCalls
                        then
                            let useful = store.HasUsefulInput sessionId |> require

                            let windowExpired =
                                match windowEnds.TryGetValue sessionId with
                                | true, due -> now >= due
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
                                        let request = makeRequest session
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

                                                Ok(Some compact)
                                            | None when
                                                not rejected
                                                && not controls.compactRequested
                                                && estimated + settings.limits.maxOutputTokens
                                                   <= settings.context.windowTokens
                                                ->
                                                Ok(Some request)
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
                                                | Error reason -> Error reason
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

                                                    if fitted.inputs.IsEmpty then Ok None else Ok(Some fitted)
                                            | None ->
                                                Error
                                                    "The request cannot fit the context window without dropping input or splitting a tool round. Reduce the input or increase the configured context window."
                                        else
                                            Ok(Some request)
                                    with failure ->
                                        Error failure.Message

                                match prepared with
                                | Error reason when reason = StoreRecords.staleRequest -> started <- true
                                | Error reason ->
                                    store.PauseContext(settings.contentLimits, sessionId, reason) |> require
                                    reportDispatch sessionId reason
                                | Ok None -> ()
                                | Ok(Some request) ->
                                    let claimed =
                                        match request.purpose with
                                        | ModelPurpose.Respond ->
                                            store.ClaimTurn(request, (modelFor request).adapter, settings.clock ())
                                        | ModelPurpose.Compact _ ->
                                            store.ClaimCompaction(
                                                request,
                                                (modelFor request).adapter,
                                                settings.clock (),
                                                expectedBinding = session.binding
                                            )
                                        | ModelPurpose.Assess _ ->
                                            store.ClaimAssessment(
                                                request,
                                                (modelFor request).adapter,
                                                settings.clock ()
                                            )

                                    match claimed with
                                    | Ok(call, attempt) ->
                                        dispatchProblems.TryRemove sessionId |> ignore
                                        start call attempt cancellation
                                        started <- true
                                    | Error reason when reason = StoreRecords.staleRequest ->
                                        // Nothing was dispatched. Retry composition from committed settings.
                                        started <- true
                                    | Error reason -> reportDispatch sessionId reason
                            else
                                match store.PrepareGoalWork(sessionId, settings.contentLimits, toolBinding) with
                                | Error reason when reason = StoreRecords.staleRequest -> started <- true
                                | Error reason ->
                                    store.PauseContext(settings.contentLimits, sessionId, reason) |> require
                                    reportDispatch sessionId reason
                                | Ok None -> ()
                                | Ok(Some(GoalWork.Checks calls)) ->
                                    for call in calls do
                                        notify (RuntimeEvent.CallChanged(call, None, CallState.Admitted))

                                    started <- started || not calls.IsEmpty
                                | Ok(Some(GoalWork.Assess request)) ->
                                    if
                                        Context.estimate request + settings.limits.maxOutputTokens > settings.context.windowTokens
                                    then
                                        store.PauseContext(
                                            settings.contentLimits,
                                            sessionId,
                                            "The goal assessment exceeds the configured context window."
                                        )
                                        |> require
                                    else
                                        match
                                            store.ClaimAssessment(
                                                request,
                                                (modelFor request).adapter,
                                                settings.clock ()
                                            )
                                        with
                                        | Ok(call, attempt) ->
                                            start call attempt cancellation
                                            started <- true
                                        | Error reason when reason = StoreRecords.staleRequest -> started <- true
                                        | Error reason -> reportDispatch sessionId reason

                    started)

            notify (RuntimeEvent.SessionChanged sessionId)
            return started
        }

    member this.RunUntilIdle(session, cancellation) =
        task {
            let mutable active = true

            while active do
                let! started = this.Step(session, cancellation)

                active <-
                    started
                    || (running.Values |> Seq.exists (fun (call, _, _) -> call.session = session))

                if active then
                    let! _ = pulse.WaitAsync(20, cancellation)
                    ()
        }

    member this.Run(cancellation: CancellationToken) =
        task {
            while not cancellation.IsCancellationRequested do
                let sessions =
                    [ yield! store.Sessions() |> require |> List.map _.id
                      yield! store.ActiveCalls() |> require |> List.map (fun (call, _) -> call.session)
                      yield! running.Values |> Seq.map (fun (call, _, _) -> call.session)
                      yield! physical.Values |> Seq.map (fun (call, _) -> call.session) ]
                    |> List.distinct

                for session in sessions do
                    let! _ = this.Step(session, cancellation)
                    ()

                let! _ = pulse.WaitAsync(20, cancellation)
                ()
        }

    member _.EstimateContext(sessionId) =
        lock transitionGate (fun () ->
            try
                // A refreshed notes presentation is recorded only when a real
                // request starts. A client query never writes that presentation.
                if (store.PresentationEpoch sessionId |> require).IsSome then
                    None
                else
                    store.Session sessionId
                    |> require
                    |> Option.map (composeRequest >> Context.estimate)
            with _ ->
                None)

    member _.IsBusy =
        lock transitionGate (fun () ->
            completionNeedsScan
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
                            || (store.ActiveCalls()
                                |> require
                                |> List.exists (fun (call, state) -> call.session = session.id && state = "admitted")))))))

    /// Work that can progress without another client request, including future retries,
    /// deadlines, and deferred completions. This also covers startup before the first scan.
    member this.HasPendingWork =
        lock transitionGate (fun () ->
            completionNeedsScan
            || not running.IsEmpty
            || (physical.Values |> Seq.exists (fun (_, work) -> not work.IsCompleted))
            || (store.HasPendingTimer() |> require)
            || (store.Sessions()
                |> require
                |> List.exists (fun session ->
                    store.Goal session.id
                    |> require
                    |> Option.exists (fun goal -> Goals.isOpen goal && goal.definition.deadline.IsSome)))
            || (store.ActiveCalls()
                |> require
                |> List.exists (fun (call, state) ->
                    if state = "running" then
                        true
                    elif state = "blocked" then
                        match call.target with
                        | CallTarget.Tool(tool, _) ->
                            tools
                            |> Map.tryFind tool.name
                            |> Option.exists (fun adapter ->
                                adapter.reconcile.IsSome && ToolAdapter.matches call tool adapter)
                        | _ -> false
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
            || this.IsBusy)

    member _.Drain() =
        task {
            let active = running.Values |> Seq.toArray

            for _, cancel, _ in active do
                cancel.Cancel()

            do! active |> Array.map (fun (_, _, work) -> work) |> Task.WhenAll
        }
