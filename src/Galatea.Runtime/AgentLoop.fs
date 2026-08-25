namespace Galatea.Runtime

open System
open System.Diagnostics
open System.Globalization
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type ModelAdapter =
    { adapter: string
      decide: AttemptContext -> ModelContext -> CancellationToken -> Task<CallOutcome<Galatea.Core.ModelResponse>> }

type CapabilityAdapter =
    { adapter: string
      fingerprint: CapabilityFingerprint
      replayPolicy: ReplayPolicy
      createsResultEvent: bool
      exclusionKey: OperationId -> CapabilityCall -> Result<ExclusionKey option, Problem>
      reconcile:
          (AttemptContext -> CapabilityCall -> CancellationToken -> Task<CallOutcome<AgentContent option>>) option
      execute: AttemptContext -> CapabilityCall -> CancellationToken -> Task<CallOutcome<AgentContent option>> }

type AgentLoopSettings =
    { contentLimits: ContentLimits
      viewLimits: CurrentViewLimits
      workLimits: AgentWorkLimits
      decisionBlocker: EventId option
      modelAttemptTimeout: TimeSpan
      operationAttemptTimeout: TimeSpan
      clock: unit -> int64
      buildContext: AgentState -> AgentEvent -> Result<AgentContextSnapshot, string>
      model: ModelAdapter
      resolveCapability: CapabilityCall -> CapabilityAdapter option }

[<RequireQualifiedAccess>]
type AgentLoopStep =
    | Idle
    | RetryLater
    | OperationProcessed

[<RequireQualifiedAccess>]
type AgentLoopFailure =
    | Store of AgentStoreError
    | StatePayload of string
    | EventPayload of string
    | CallPayload of string
    | AttemptPayload of string
    | Context of string
    | Thread of ThreadContextError
    | Identity of IdentityError
    | Transition of TransitionError
    | MissingAdapter of string
    | InvalidAdapter

module AgentLoop =

    let private store result =
        Result.mapError AgentLoopFailure.Store result

    let private contentFromText (limits: ContentLimits) message =
        let create value =
            match ExactText.tryCreate limits.maxInlineUtf8Bytes value with
            | Error error -> Error(sprintf "%A" error)
            | Ok text ->
                AgentContent.tryCreate limits [ ContentPart.Text text ]
                |> Result.mapError (sprintf "%A")

        match create message with
        | Ok content -> content
        | Error _ ->
            create "operation could not be completed"
            |> Result.defaultWith (fun error -> invalidOp (sprintf "diagnostic content is invalid: %A" error))

    let private problem limits message =
        contentFromText limits message |> Problem.create

    let private exceptionProblem limits (failure: exn) =
        let message =
            if String.IsNullOrWhiteSpace failure.Message then
                failure.GetType().Name
            else
                failure.Message

        problem limits message

    let private adapterSource adapter channel =
        if String.IsNullOrWhiteSpace adapter then
            Error AgentLoopFailure.InvalidAdapter
        else
            EventSource.tryCreate adapter channel None
            |> Result.mapError (fun _ -> AgentLoopFailure.InvalidAdapter)

    let private deadline startedAt (timeout: TimeSpan) =
        let milliseconds = int64 timeout.TotalMilliseconds

        if milliseconds < 1L || startedAt > Int64.MaxValue - milliseconds then
            Error(AgentLoopFailure.Context "attempt deadline is invalid")
        else
            Ok(startedAt + milliseconds)

    let private after delta value =
        if delta < 0L || value > Int64.MaxValue - delta then
            Int64.MaxValue
        else
            value + delta

    let private attemptContext (row: AttemptRow) =
        match OperationId.tryParse row.operationId, AttemptId.tryParse row.id with
        | Ok operationId, Ok attemptId ->
            Ok
                { operationId = operationId
                  attemptId = attemptId
                  kind = row.kind
                  deadline = Instant row.deadline }
        | Error error, _
        | _, Error error -> Error(AgentLoopFailure.Identity error)

    let private observeLate attemptId (work: Task<'value>) =
        work.ContinueWith(
            (fun (completed: Task<'value>) ->
                if completed.IsFaulted then
                    ignore completed.Exception

                Trace.TraceInformation(sprintf "late adapter completion ignored for attempt %s" attemptId)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    let private invoke
        (limits: ContentLimits)
        (clock: unit -> int64)
        (context: AttemptContext)
        (call: CancellationToken -> Task<CallOutcome<'output>>)
        (cancellation: CancellationToken)
        =
        task {
            let (Instant deadlineAt) = context.deadline
            let remaining = max 0L (deadlineAt - clock ())
            use linked = CancellationTokenSource.CreateLinkedTokenSource cancellation

            let started =
                try
                    Ok(call linked.Token)
                with
                | :? OperationCanceledException -> Error(problem limits "attempt was canceled")
                | failure -> Error(exceptionProblem limits failure)

            match started with
            | Error failure -> return CallOutcome.Indeterminate failure
            | Ok work ->
                let delay = Task.Delay(TimeSpan.FromMilliseconds(float remaining), cancellation)
                let! completed = Task.WhenAny(work, delay)

                if obj.ReferenceEquals(completed, work) then
                    try
                        return! work
                    with
                    | :? OperationCanceledException ->
                        return CallOutcome.Indeterminate(problem limits "attempt was canceled")
                    | failure -> return CallOutcome.Indeterminate(exceptionProblem limits failure)
                else
                    linked.Cancel()
                    observeLate (AttemptId.toText context.attemptId) work

                    return
                        CallOutcome.Indeterminate(
                            problem
                                limits
                                (if cancellation.IsCancellationRequested then
                                     "attempt was canceled"
                                 else
                                     "attempt deadline elapsed")
                        )
        }

    let private recordedOutcome limits now storeHandle =
        function
        | CallOutcome.Returned content -> CallOutcome.Returned(AgentContentStore.record limits now storeHandle content)
        | CallOutcome.Refused value -> CallOutcome.Refused value
        | CallOutcome.Failed value -> CallOutcome.Failed value
        | CallOutcome.RetryAt(at, value) -> CallOutcome.RetryAt(at, value)
        | CallOutcome.Indeterminate value -> CallOutcome.Indeterminate value

    let private outcomeProblem =
        function
        | CallOutcome.Returned _ -> None
        | CallOutcome.Refused value
        | CallOutcome.Failed value
        | CallOutcome.RetryAt(_, value)
        | CallOutcome.Indeterminate value -> Some value

    let private completion replayPolicy canReconcile now outcome =
        match outcome with
        | CallOutcome.Returned _ -> OperationCompletion.Settle
        | CallOutcome.Refused value
        | CallOutcome.Failed value -> OperationCompletion.Block(Codec.encode value)
        | CallOutcome.RetryAt(Instant readyAt, _) -> OperationCompletion.RetryAt readyAt
        | CallOutcome.Indeterminate value ->
            match replayPolicy, canReconcile with
            | ReplayPolicy.Repeatable, _
            | ReplayPolicy.AtMostOnce, true -> OperationCompletion.RetryAt(after 1000L now)
            | ReplayPolicy.AtMostOnce, false -> OperationCompletion.Block(Codec.encode value)

    let private contentReferences content =
        content
        |> Option.toList
        |> List.collect AgentContent.references
        |> List.distinct

    let private changeReferences =
        function
        | StateChange.ReplaceProfile content
        | StateChange.CreateGoal content
        | StateChange.ReviseGoal(_, content) -> AgentContent.references content
        | StateChange.CreateMemory(body, _)
        | StateChange.ReviseMemory(_, body) -> body |> MemoryBody.content |> AgentContent.references
        | StateChange.ChangeGoalStatus _
        | StateChange.SetMemoryPin _
        | StateChange.RetireMemory _ -> []

    let private callReferences =
        function
        | CapabilityCall.Reply content -> AgentContent.references content
        | CapabilityCall.Tool request -> request |> ToolRequest.input |> AgentContent.references
        | CapabilityCall.ScheduleReminder(_, _, content) -> AgentContent.references content
        | CapabilityCall.CancelReminder _ -> []

    let private dueAt acceptedAt =
        function
        | CapabilityCall.ScheduleReminder(_, due, _) ->
            ReminderDue.resolve (Instant acceptedAt) due
            |> Result.map (fun (Instant value) -> value)
            |> Result.mapError (fun _ -> AgentLoopFailure.CallPayload "reminder due time is invalid")
        | _ -> Ok acceptedAt

    let private reminderId threadId key =
        ReminderId.derive [ threadId; ReminderKey.value key ]
        |> Result.map ReminderId.toText
        |> Result.mapError AgentLoopFailure.Identity

    let private callOperation settings basis attemptId eventId threadId createdAt (validated: ValidatedCall) =
        let call = ValidatedCall.call validated
        let position = ValidatedCall.position validated

        match settings.resolveCapability call with
        | None -> Error(AgentLoopFailure.MissingAdapter(sprintf "%A" (CapabilityCall.capability call)))
        | Some adapter when String.IsNullOrWhiteSpace adapter.adapter -> Error AgentLoopFailure.InvalidAdapter
        | Some adapter ->
            let capability = CapabilityCall.capability call

            if DecisionBasis.capabilityFingerprint capability basis <> Some adapter.fingerprint then
                Error(AgentLoopFailure.Context "capability activation changed")
            else
                let positionText = position.ToString(CultureInfo.InvariantCulture)

                OperationId.derive [ attemptId; "call"; positionText ]
                |> Result.mapError AgentLoopFailure.Identity
                |> Result.bind (fun operationId ->
                    match adapter.exclusionKey operationId call, dueAt createdAt call with
                    | Error value, _ -> Error(AgentLoopFailure.Context(sprintf "%A" (Problem.detail value)))
                    | _, Error failure -> Error failure
                    | Ok exclusion, Ok readyAt ->
                        let subjectAndReminderSlot =
                            match call with
                            | CapabilityCall.ScheduleReminder(key, _, _) ->
                                reminderId threadId key |> Result.map (fun id -> Some id, true)
                            | _ -> Ok(None, false)

                        subjectAndReminderSlot
                        |> Result.map (fun (subject, reservesReminderSlot) ->
                            { id = OperationId.toText operationId
                              position = 0L
                              threadId = threadId
                              eventId = eventId
                              subjectId = subject
                              parentAttemptId = Some attemptId
                              parentPosition = Some(int64 position)
                              kind = OperationKind.ofCall call
                              payload = Some(Codec.encode call)
                              state = OperationState.Open
                              problem = None
                              readyAt = readyAt
                              adapter = Some adapter.adapter
                              fingerprint =
                                adapter.fingerprint
                                |> CapabilityFingerprint.digest
                                |> ContentDigest.toText
                                |> Some
                              replayPolicy = adapter.replayPolicy
                              createsResultEvent = adapter.createsResultEvent
                              reservesReminderSlot = reservesReminderSlot
                              exclusionKey = exclusion |> Option.map ExclusionKey.value
                              createdAt = createdAt
                              updatedAt = createdAt }))

    let private callOperations settings basis attemptId eventId threadId createdAt calls =
        calls
        |> List.fold
            (fun result call ->
                result
                |> Result.bind (fun rows ->
                    callOperation settings basis attemptId eventId threadId createdAt call
                    |> Result.map (fun row -> row :: rows)))
            (Ok [])
        |> Result.map List.rev

    let private derivedEvent limits id thread source kind content createdAt =
        AgentEvent.tryAdmit limits id thread source kind content
        |> Result.mapError (sprintf "%A" >> AgentLoopFailure.EventPayload)
        |> Result.map (AgentInbox.encodedEventRow source createdAt >> fst)

    let private continuationEvent settings attemptId thread content createdAt =
        EventId.derive [ attemptId; "continuation" ]
        |> Result.mapError AgentLoopFailure.Identity
        |> Result.bind (fun id ->
            adapterSource settings.model.adapter "continuation"
            |> Result.bind (fun source ->
                derivedEvent
                    settings.contentLimits
                    id
                    thread
                    source
                    EventKind.Continuation
                    (AgentContent.content content)
                    createdAt))

    let private resultEvent
        (settings: AgentLoopSettings)
        (operation: OperationRow)
        (adapter: string)
        (content: AgentContent option)
        createdAt
        =
        EventId.derive [ operation.id; "result" ]
        |> Result.mapError AgentLoopFailure.Identity
        |> Result.bind (fun id ->
            ThreadId.tryParse operation.threadId
            |> Result.mapError AgentLoopFailure.Identity
            |> Result.bind (fun thread ->
                adapterSource adapter "result"
                |> Result.bind (fun source ->
                    derivedEvent
                        settings.contentLimits
                        id
                        thread
                        source
                        EventKind.CapabilityResult
                        (content |> Option.map AgentContent.content |> Option.defaultValue [])
                        createdAt)))

    let private cancellationTarget threadId =
        function
        | CapabilityCall.CancelReminder key -> reminderId threadId key |> Result.map Some
        | _ -> Ok None

    let private decodeState (settings: AgentLoopSettings) (row: StateRow) =
        AgentSession.decode settings.viewLimits row
        |> Result.mapError (sprintf "%A" >> AgentLoopFailure.StatePayload)

    let private decodeThread (row: ThreadRow) =
        Codec.decode<ThreadContext> row.payload
        |> Result.mapError (fun failure -> AgentLoopFailure.Context failure)

    let private prepareDecision
        (settings: AgentLoopSettings)
        (event: AgentEvent)
        (attemptId: string)
        (response: ModelResponse)
        (basis: DecisionBasis)
        completedAt
        (stateRow: StateRow)
        (threadRow: ThreadRow)
        =
        if settings.decisionBlocker = Some(AgentEvent.id event) then
            Error DecisionCommitRejection.DecisionBlocked
        else
            match decodeState settings stateRow, decodeThread threadRow with
            | Error _, _
            | _, Error _ -> Error DecisionCommitRejection.DecisionBlocked
            | Ok current, Ok thread ->
                let expectedThread = basis |> DecisionBasis.threadRevision |> Revision.value

                if
                    not (AgentState.matches basis current)
                    || threadRow.revision <> expectedThread
                    || ThreadId.toText (ThreadContext.id thread) <> threadRow.id
                then
                    Error DecisionCommitRejection.Stale
                else
                    match
                        Transition.validate settings.viewLimits (AgentState.views current) event basis response.decision
                    with
                    | Error _ -> Error DecisionCommitRejection.DecisionBlocked
                    | Ok transition ->
                        match ThreadContext.advance thread with
                        | Error _ -> Error DecisionCommitRejection.DecisionBlocked
                        | Ok nextThread ->
                            let nextState =
                                AgentState.tryWithViews (ValidatedTransition.nextViews transition) current
                                |> Result.defaultWith (fun error ->
                                    invalidOp (sprintf "state revision failed: %A" error))

                            match
                                callOperations
                                    settings
                                    basis
                                    attemptId
                                    (EventId.toText (AgentEvent.id event))
                                    (ThreadId.toText (AgentEvent.thread event))
                                    completedAt
                                    (ValidatedTransition.calls transition)
                            with
                            | Error(AgentLoopFailure.Context _) -> Error DecisionCommitRejection.Stale
                            | Error _ -> Error DecisionCommitRejection.DecisionBlocked
                            | Ok calls ->
                                let continuation =
                                    match ValidatedTransition.continuation transition with
                                    | None -> Ok None
                                    | Some content ->
                                        continuationEvent
                                            settings
                                            attemptId
                                            (AgentEvent.thread event)
                                            content
                                            completedAt
                                        |> Result.map Some

                                match continuation with
                                | Error _ -> Error DecisionCommitRejection.DecisionBlocked
                                | Ok continuation ->
                                    let references =
                                        [ yield! response.evidence |> AgentContent.references

                                          for change in Decision.changes response.decision do
                                              yield! changeReferences change

                                          for call in Decision.calls response.decision do
                                              yield! callReferences call

                                          match Decision.continuation response.decision with
                                          | Some content -> yield! AgentContent.references content
                                          | None -> () ]
                                        |> List.distinct

                                    Ok
                                        { statePayload =
                                            if List.isEmpty (Decision.changes response.decision) then
                                                None
                                            else
                                                Some(Codec.encode nextState)
                                          threadId = threadRow.id
                                          threadRevision = threadRow.revision
                                          threadPayload = Codec.encode nextThread
                                          calls = calls
                                          continuation = continuation
                                          contentReferences = references }

    let private rejectionProblem settings =
        function
        | DecisionCommitRejection.Stale -> problem settings.contentLimits "decision basis became stale"
        | DecisionCommitRejection.DecisionBlocked -> problem settings.contentLimits "decision was rejected"
        | DecisionCommitRejection.InvalidReference ->
            problem settings.contentLimits "decision references unavailable content"
        | DecisionCommitRejection.WorkLimit limit ->
            problem settings.contentLimits (sprintf "decision exceeds %A capacity" limit)

    let private completeReturnedModel
        settings
        storeHandle
        event
        (attempt: AttemptRow)
        basis
        (response: ModelResponse)
        recorded
        completedAt
        =
        let attemptId = attempt.id
        let returned = CallOutcome.Returned recorded |> Codec.encode
        let decision = Codec.encode response.decision
        let applied = Codec.encode DecisionOutcome.Applied

        let rejected rejection =
            let outcome =
                match rejection with
                | DecisionCommitRejection.Stale -> DecisionOutcome.Stale
                | _ -> DecisionOutcome.Rejected(rejectionProblem settings rejection)

            Codec.encode outcome, after 1L completedAt

        AgentStore.commitDecision
            settings.workLimits
            storeHandle
            attemptId
            completedAt
            returned
            decision
            applied
            rejected
            (prepareDecision settings event attemptId response basis completedAt)
        |> store

    let private finishModelOutcome settings storeHandle (attempt: AttemptRow) completedAt outcome =
        let recorded: CallOutcome<RecordedOutput> =
            match outcome with
            | CallOutcome.Refused value -> CallOutcome.Refused value
            | CallOutcome.Failed value -> CallOutcome.Failed value
            | CallOutcome.RetryAt(at, value) -> CallOutcome.RetryAt(at, value)
            | CallOutcome.Indeterminate value -> CallOutcome.Indeterminate value
            | CallOutcome.Returned _ -> invalidArg (nameof outcome) "returned model responses require decision commit"

        AgentStore.completeAttempt
            storeHandle
            attempt.id
            completedAt
            (Codec.encode recorded)
            None
            None
            (completion ReplayPolicy.Repeatable false completedAt recorded)
        |> store

    let private processModel
        (settings: AgentLoopSettings)
        storeHandle
        (operation: OperationRow)
        (cancellation: CancellationToken)
        =
        task {
            match
                AgentStore.readState storeHandle |> store, AgentStore.readEvent storeHandle operation.eventId |> store
            with
            | Error failure, _
            | _, Error failure -> return Error failure
            | Ok stateRow, Ok eventRow ->
                match decodeState settings stateRow, StoredPayload.event eventRow with
                | Error failure, _ -> return Error failure
                | _, Error failure -> return Error(AgentLoopFailure.EventPayload failure)
                | Ok state, Ok event ->
                    match settings.buildContext state event with
                    | Error failure -> return Error(AgentLoopFailure.Context failure)
                    | Ok snapshot ->
                        let startedAt = settings.clock ()

                        match deadline startedAt settings.modelAttemptTimeout with
                        | Error failure -> return Error failure
                        | Ok deadlineAt ->
                            let request: StoredModelRequest =
                                { context = snapshot.context
                                  basis = snapshot.basis }

                            match
                                AgentStore.startAttempt
                                    storeHandle
                                    operation.id
                                    AttemptKind.Execute
                                    settings.model.adapter
                                    startedAt
                                    deadlineAt
                                    (Some(Codec.encode request))
                                |> store
                            with
                            | Error(AgentLoopFailure.Store { reason = AgentStoreFailure.Conflict }) ->
                                return Ok AgentLoopStep.RetryLater
                            | Error failure -> return Error failure
                            | Ok(_, attempt) ->
                                match attemptContext attempt with
                                | Error failure -> return Error failure
                                | Ok context ->
                                    let! outcome =
                                        invoke
                                            settings.contentLimits
                                            settings.clock
                                            context
                                            (settings.model.decide context snapshot.context)
                                            cancellation

                                    let completedAt = settings.clock ()

                                    match outcome with
                                    | CallOutcome.Returned response ->
                                        let recorded =
                                            AgentContentStore.record
                                                settings.contentLimits
                                                completedAt
                                                storeHandle
                                                (Some response.evidence)

                                        match
                                            completeReturnedModel
                                                settings
                                                storeHandle
                                                event
                                                attempt
                                                snapshot.basis
                                                response
                                                recorded
                                                completedAt
                                        with
                                        | Ok DecisionCommitResult.Applied ->
                                            match AgentSession.read settings.viewLimits storeHandle with
                                            | Ok committed ->
                                                match AgentViews.rebuildState storeHandle committed with
                                                | Ok _ -> ()
                                                | Error failure ->
                                                    Trace.TraceWarning(sprintf "state view rebuild failed: %A" failure)
                                            | Error failure ->
                                                Trace.TraceWarning(sprintf "state view refresh failed: %A" failure)

                                            return Ok AgentLoopStep.OperationProcessed
                                        | Ok(DecisionCommitResult.NotApplied _) ->
                                            return Ok AgentLoopStep.OperationProcessed
                                        | Error failure -> return Error failure
                                    | _ ->
                                        match finishModelOutcome settings storeHandle attempt completedAt outcome with
                                        | Ok() -> return Ok AgentLoopStep.OperationProcessed
                                        | Error failure -> return Error failure
        }

    let private fingerprintText (adapter: CapabilityAdapter) =
        adapter.fingerprint |> CapabilityFingerprint.digest |> ContentDigest.toText

    let private validAdapter (operation: OperationRow) call (adapter: CapabilityAdapter) =
        match OperationId.tryParse operation.id with
        | Error _ -> false
        | Ok operationId ->
            match adapter.exclusionKey operationId call with
            | Error _ -> false
            | Ok exclusion ->
                operation.adapter = Some adapter.adapter
                && operation.fingerprint = Some(fingerprintText adapter)
                && operation.replayPolicy = adapter.replayPolicy
                && operation.createsResultEvent = adapter.createsResultEvent
                && operation.exclusionKey = (exclusion |> Option.map ExclusionKey.value)

    let private latestIndeterminate (attempts: AttemptRow list) =
        match List.tryLast attempts with
        | None -> Ok false
        | Some attempt ->
            match attempt.outcome with
            | None -> Error(AgentLoopFailure.AttemptPayload "completed attempt outcome is missing")
            | Some encoded ->
                Codec.decode<CallOutcome<RecordedOutput>> encoded
                |> Result.mapError AgentLoopFailure.AttemptPayload
                |> Result.map (function
                    | CallOutcome.Indeterminate _ -> true
                    | _ -> false)

    let private block (settings: AgentLoopSettings) storeHandle (operation: OperationRow) message =
        AgentStore.blockOperation
            storeHandle
            operation.id
            (problem settings.contentLimits message |> Codec.encode)
            (settings.clock ())
        |> store

    let private processCapability
        (settings: AgentLoopSettings)
        storeHandle
        (operation: OperationRow)
        (cancellation: CancellationToken)
        =
        task {
            match StoredPayload.call operation with
            | Error failure -> return Error(AgentLoopFailure.CallPayload failure)
            | Ok call ->
                match settings.resolveCapability call with
                | None ->
                    match block settings storeHandle operation "capability adapter is unavailable" with
                    | Ok() -> return Ok AgentLoopStep.OperationProcessed
                    | Error failure -> return Error failure
                | Some adapter when not (validAdapter operation call adapter) ->
                    match block settings storeHandle operation "capability activation changed" with
                    | Ok() -> return Ok AgentLoopStep.OperationProcessed
                    | Error failure -> return Error failure
                | Some adapter ->
                    match AgentStore.attemptsByOperation storeHandle operation.id |> store with
                    | Error failure -> return Error failure
                    | Ok attempts ->
                        match latestIndeterminate attempts with
                        | Error failure -> return Error failure
                        | Ok indeterminate ->
                            let attemptKind, invocation =
                                if indeterminate then
                                    match adapter.reconcile, adapter.replayPolicy with
                                    | Some reconcile, _ -> Some AttemptKind.Reconcile, Some reconcile
                                    | None, ReplayPolicy.Repeatable -> Some AttemptKind.Execute, Some adapter.execute
                                    | None, ReplayPolicy.AtMostOnce -> None, None
                                else
                                    Some AttemptKind.Execute, Some adapter.execute

                            match attemptKind, invocation with
                            | None, _
                            | _, None ->
                                match
                                    block
                                        settings
                                        storeHandle
                                        operation
                                        "indeterminate operation requires reconciliation"
                                with
                                | Ok() -> return Ok AgentLoopStep.OperationProcessed
                                | Error failure -> return Error failure
                            | Some kind, Some invokeAdapter ->
                                let startedAt = settings.clock ()

                                match deadline startedAt settings.operationAttemptTimeout with
                                | Error failure -> return Error failure
                                | Ok deadlineAt ->
                                    match
                                        AgentStore.startAttempt
                                            storeHandle
                                            operation.id
                                            kind
                                            adapter.adapter
                                            startedAt
                                            deadlineAt
                                            None
                                        |> store
                                    with
                                    | Error(AgentLoopFailure.Store { reason = AgentStoreFailure.Conflict }) ->
                                        return Ok AgentLoopStep.RetryLater
                                    | Error failure -> return Error failure
                                    | Ok(_, attempt) ->
                                        match attemptContext attempt with
                                        | Error failure -> return Error failure
                                        | Ok context ->
                                            let! outcome =
                                                invoke
                                                    settings.contentLimits
                                                    settings.clock
                                                    context
                                                    (invokeAdapter context call)
                                                    cancellation

                                            let completedAt = settings.clock ()

                                            let recorded =
                                                recordedOutcome settings.contentLimits completedAt storeHandle outcome

                                            let operationCompletion =
                                                match recorded with
                                                | CallOutcome.Refused _
                                                | CallOutcome.Failed _ when adapter.createsResultEvent ->
                                                    OperationCompletion.Settle
                                                | _ ->
                                                    completion
                                                        adapter.replayPolicy
                                                        (Option.isSome adapter.reconcile)
                                                        completedAt
                                                        recorded

                                            let resultContent =
                                                match outcome with
                                                | CallOutcome.Returned content -> Some content
                                                | CallOutcome.Refused value
                                                | CallOutcome.Failed value -> Some(Some(Problem.detail value))
                                                | CallOutcome.RetryAt _
                                                | CallOutcome.Indeterminate _ -> None

                                            let result =
                                                match
                                                    resultContent, operationCompletion, adapter.createsResultEvent
                                                with
                                                | Some content, OperationCompletion.Settle, true ->
                                                    resultEvent settings operation adapter.adapter content completedAt
                                                    |> Result.map Some
                                                | _, _, _ -> Ok None

                                            match result with
                                            | Error failure -> return Error failure
                                            | Ok event ->
                                                let references =
                                                    match outcome with
                                                    | CallOutcome.Returned content -> contentReferences content
                                                    | CallOutcome.Refused value
                                                    | CallOutcome.Failed value ->
                                                        value |> Problem.detail |> Some |> contentReferences
                                                    | CallOutcome.RetryAt _
                                                    | CallOutcome.Indeterminate _ -> []

                                                let canceled =
                                                    match outcome with
                                                    | CallOutcome.Returned _ ->
                                                        cancellationTarget operation.threadId call
                                                    | _ -> Ok None

                                                match canceled with
                                                | Error failure -> return Error failure
                                                | Ok canceled ->
                                                    match
                                                        AgentStore.completeCapability
                                                            storeHandle
                                                            attempt.id
                                                            completedAt
                                                            (Codec.encode recorded)
                                                            operationCompletion
                                                            references
                                                            canceled
                                                            event
                                                        |> store
                                                    with
                                                    | Ok _ -> return Ok AgentLoopStep.OperationProcessed
                                                    | Error failure -> return Error failure
        }

    let private recoverAttempt
        contentLimits
        clock
        (resolveCapability: CapabilityCall -> CapabilityAdapter option)
        storeHandle
        (attempt: AttemptRow)
        =
        task {
            match AgentStore.readOperation storeHandle attempt.operationId |> store with
            | Error failure -> return Error failure
            | Ok operation ->
                let now = clock ()
                let value = problem contentLimits "attempt was interrupted before completion"
                let outcome: CallOutcome<RecordedOutput> = CallOutcome.Indeterminate value

                let operationCompletion =
                    if operation.kind = OperationKind.Model then
                        OperationCompletion.RetryAt now
                    else
                        match StoredPayload.call operation with
                        | Error _ -> OperationCompletion.Block(Codec.encode value)
                        | Ok call ->
                            match resolveCapability call with
                            | Some adapter when validAdapter operation call adapter ->
                                completion adapter.replayPolicy (Option.isSome adapter.reconcile) now outcome
                            | _ -> OperationCompletion.Block(Codec.encode value)

                match
                    AgentStore.completeAttempt
                        storeHandle
                        attempt.id
                        now
                        (Codec.encode outcome)
                        None
                        None
                        operationCompletion
                    |> store
                with
                | Ok() -> return Ok()
                | Error failure -> return Error failure
        }

    let recover
        contentLimits
        clock
        _operationAttemptTimeout
        (resolveCapability: CapabilityCall -> CapabilityAdapter option)
        storeHandle
        (cancellation: CancellationToken)
        =
        task {
            match AgentStore.runningAttempts storeHandle |> store with
            | Error failure -> return Error failure
            | Ok attempts ->
                let mutable failure = None
                let mutable index = 0

                while index < attempts.Length && Option.isNone failure do
                    cancellation.ThrowIfCancellationRequested()
                    let! result = recoverAttempt contentLimits clock resolveCapability storeHandle attempts[index]

                    match result with
                    | Ok() -> ()
                    | Error value -> failure <- Some value

                    index <- index + 1

                match failure with
                | Some value -> return Error value
                | None -> return Ok attempts.Length
        }

    let recoverModelAttempts contentLimits clock storeHandle (cancellation: CancellationToken) =
        task {
            match AgentStore.runningAttempts storeHandle |> store with
            | Error failure -> return Error failure
            | Ok attempts ->
                let models =
                    attempts |> List.filter (fun attempt -> Option.isSome attempt.modelThreadId)

                let mutable failure = None
                let mutable index = 0

                while index < models.Length && Option.isNone failure do
                    cancellation.ThrowIfCancellationRequested()
                    let attempt = models[index]
                    let now = clock ()

                    let outcome: CallOutcome<RecordedOutput> =
                        CallOutcome.Indeterminate(problem contentLimits "model attempt was interrupted")

                    match
                        AgentStore.completeAttempt
                            storeHandle
                            attempt.id
                            now
                            (Codec.encode outcome)
                            None
                            None
                            (OperationCompletion.RetryAt now)
                        |> store
                    with
                    | Ok() -> ()
                    | Error value -> failure <- Some value

                    index <- index + 1

                match failure with
                | Some value -> return Error value
                | None -> return Ok models.Length
        }

    let private advanceOperation settings storeHandle (operation: OperationRow) cancellation =
        if operation.kind = OperationKind.Model then
            processModel settings storeHandle operation cancellation
        else
            processCapability settings storeHandle operation cancellation

    let private advanceSelected
        settings
        storeHandle
        (selected: Result<OperationRow option, AgentStoreError>)
        cancellation
        =
        match selected with
        | Error failure -> Task.FromResult(Error(AgentLoopFailure.Store failure))
        | Ok None -> Task.FromResult(Ok AgentLoopStep.Idle)
        | Ok(Some operation) -> advanceOperation settings storeHandle operation cancellation

    let advance settings storeHandle cancellation =
        AgentStore.nextEligible storeHandle (settings.clock ())
        |> fun selected -> advanceSelected settings storeHandle selected cancellation

    let advanceExcludingThreads settings storeHandle excludedThreadIds cancellation =
        AgentStore.nextEligibleExcluding storeHandle excludedThreadIds (settings.clock ())
        |> fun selected -> advanceSelected settings storeHandle selected cancellation

    let advanceThread settings storeHandle thread cancellation =
        AgentStore.nextEligibleInThread storeHandle (ThreadId.toText thread) (settings.clock ())
        |> fun selected -> advanceSelected settings storeHandle selected cancellation

    let advanceCapabilityInThread settings storeHandle thread cancellation =
        AgentStore.nextCapabilityInThread storeHandle (ThreadId.toText thread) (settings.clock ())
        |> fun selected -> advanceSelected settings storeHandle selected cancellation
