namespace Galatea.Runtime

open System
open System.Globalization
open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type AgentModelResult =
    | Decided of decision: Decision * evidence: byte[]
    | Refused of evidence: byte[]
    | Failed of evidence: byte[]
    | Unknown of evidence: byte[]

type AgentModel =
    { adapter: string
      decide: string -> ModelContext -> CancellationToken -> Task<AgentModelResult> }

[<RequireQualifiedAccess>]
type EffectResult =
    | Returned of StateContent option
    | Refused of StateContent
    | Failed of StateContent
    | Unknown of StateContent

type EffectHandler =
    { adapter: string
      policy: AttemptPolicy
      recover: (string -> Effect -> CancellationToken -> Task<EffectResult option>) option
      execute: string -> Effect -> CancellationToken -> Task<EffectResult> }

type AgentLoopSettings =
    { contentLimits: ContentLimits
      viewLimits: CurrentViewLimits
      workLimits: AgentWorkLimits
      decisionBlocker: EventId option
      modelAttemptTimeout: TimeSpan
      operationAttemptTimeout: TimeSpan
      clock: unit -> int64
      buildContext: AgentState -> AgentEvent -> Result<AgentContextSnapshot, string>
      model: AgentModel
      resolveEffect: Effect -> EffectHandler option }

[<RequireQualifiedAccess>]
type AgentLoopStep =
    | Idle
    | RetryLater
    | EventProcessed
    | OperationProcessed

[<RequireQualifiedAccess>]
type AgentLoopFailure =
    | Store of AgentStoreError
    | StatePayload of string
    | EventPayload of string
    | EffectPayload of string
    | Context of string
    | Thread of ThreadContextError
    | Identity of IdentityError
    | Transition of TransitionError
    | MissingHandler of string
    | InvalidAdapter

module AgentLoop =

    let private store (result: Result<'value, AgentStoreError>) : Result<'value, AgentLoopFailure> =
        Result.mapError AgentLoopFailure.Store result

    let private effectSource adapter =
        if String.IsNullOrWhiteSpace adapter then
            Error AgentLoopFailure.InvalidAdapter
        else
            EventSource.tryCreate adapter "operation" None
            |> Result.mapError (fun _ -> AgentLoopFailure.InvalidAdapter)

    let private isExternal =
        function
        | Effect.Reply _
        | Effect.CallTool _ -> true
        | _ -> false

    let private reservesActiveOperation effect =
        isExternal effect
        || (match effect with
            | Effect.ScheduleReminder _ -> true
            | _ -> false)

    let private workLimitMessage =
        function
        | AgentWorkLimit.PendingEvents -> "pending event capacity is exhausted"
        | AgentWorkLimit.ActiveOperations -> "active operation capacity is exhausted"
        | AgentWorkLimit.Reminders -> "reminder capacity is exhausted"

    let private dueAt acceptedAt =
        function
        | Effect.ScheduleReminder(request, _) ->
            ReminderSchedule.resolve (Instant acceptedAt) request
            |> Result.mapError (fun _ -> AgentLoopFailure.EffectPayload "invalid reminder schedule")
            |> Result.bind (fun schedule ->
                ReminderSchedule.tryOccurrence schedule 1L
                |> Result.mapError (fun _ -> AgentLoopFailure.EffectPayload "invalid reminder occurrence"))
            |> Result.bind (function
                | Some(Instant value) -> Ok(Some value)
                | None -> Error(AgentLoopFailure.EffectPayload "empty reminder schedule"))
        | _ -> Ok None

    let private operationId eventId (position: int64) =
        OperationId.derive [ eventId; "model"; position.ToString(CultureInfo.InvariantCulture) ]
        |> Result.map OperationId.toText
        |> Result.mapError AgentLoopFailure.Identity

    let private effectRow eventId threadId modelId position createdAt (effect: ValidatedEffect, due) =
        let value = ValidatedEffect.effect effect

        let positionText =
            (ValidatedEffect.position effect).ToString(CultureInfo.InvariantCulture)

        let id =
            OperationId.derive [ eventId; positionText ]
            |> Result.map OperationId.toText
            |> Result.mapError AgentLoopFailure.Identity

        let subject =
            match value with
            | Effect.ScheduleReminder _ ->
                ReminderId.derive [ eventId; positionText ]
                |> Result.map (ReminderId.toText >> Some)
                |> Result.mapError AgentLoopFailure.Identity
            | _ -> Ok None

        match id, subject with
        | Ok id, Ok subjectId ->
            Ok
                { id = id
                  position = position
                  threadId = ThreadId.toText threadId
                  eventId = eventId
                  subjectId = subjectId
                  parentId = Some modelId
                  parentPosition = Some(int64 (ValidatedEffect.position effect))
                  kind = OperationKind.ofEffect value
                  payload = Codec.encode value
                  detailAvailable = true
                  state =
                    match due with
                    | Some _ -> OperationState.Waiting
                    | None when isExternal value -> OperationState.Ready
                    | None -> OperationState.Settled
                  dueAt = due
                  createdAt = createdAt
                  updatedAt = createdAt }
        | Error failure, _
        | _, Error failure -> Error failure

    let private effectRows eventId threadId modelId firstPosition createdAt effects =
        let rec build position rows =
            function
            | [] -> Ok(List.rev rows)
            | effect :: tail ->
                effectRow eventId threadId modelId position createdAt effect
                |> Result.bind (fun row -> build (position + 1L) (row :: rows) tail)

        build firstPosition [] effects

    let private resolveEffects acceptedAt transition =
        let rec resolve values =
            function
            | [] -> Ok(List.rev values)
            | effect :: tail ->
                effect
                |> ValidatedEffect.effect
                |> dueAt acceptedAt
                |> Result.bind (fun due -> resolve ((effect, due) :: values) tail)

        transition |> ValidatedTransition.effects |> resolve []

    let private cancellationTargets transition =
        transition
        |> ValidatedTransition.effects
        |> List.choose (
            ValidatedEffect.effect
            >> function
                | Effect.CancelReminder id -> Some(ReminderId.toText id)
                | _ -> None
        )

    let private effectContent =
        function
        | Effect.ReplaceProfile content
        | Effect.CreateGoal content
        | Effect.ReviseGoal(_, content)
        | Effect.Reply content
        | Effect.ScheduleReminder(_, content)
        | Effect.Continue content -> Some content
        | Effect.CreateMemory(body, _)
        | Effect.ReviseMemory(_, body) -> Some(MemoryBody.content body)
        | Effect.CallTool request -> Some(ToolRequest.input request)
        | Effect.ChangeGoalStatus _
        | Effect.SetMemoryPin _
        | Effect.RetireMemory _
        | Effect.CancelReminder _ -> None

    let private transitionContentReferences transition =
        [ yield! transition |> ValidatedTransition.nextViews |> CurrentViews.contentReferences

          for effect in ValidatedTransition.effects transition do
              match effect |> ValidatedEffect.effect |> effectContent with
              | Some content -> yield! StateContent.references content
              | None -> () ]
        |> List.distinct

    let private validCancellations storeHandle targets =
        let rec validate seen =
            function
            | [] -> Ok true
            | id :: _ when Set.contains id seen -> Ok false
            | id :: tail ->
                AgentStore.hasWaitingReminder storeHandle id
                |> store
                |> Result.bind (function
                    | false -> Ok false
                    | true -> validate (Set.add id seen) tail)

        validate Set.empty targets

    let private continuationEvent settings createdAt transition (rows: OperationRow list) eventPosition =
        let effects = ValidatedTransition.effects transition

        match
            List.zip effects rows
            |> List.tryPick (fun (effect, row) ->
                match ValidatedEffect.effect effect with
                | Effect.Continue content -> Some(row, content)
                | _ -> None)
        with
        | None -> Ok None
        | Some((operation: OperationRow), content) ->
            let id =
                EventId.derive [ operation.id; "continuation" ]
                |> Result.mapError AgentLoopFailure.Identity

            let source = EventSource.tryCreate "agent" "continuation" None
            let thread = ThreadId.tryParse operation.threadId

            match id, source, thread with
            | Ok eventId, Ok eventSource, Ok threadId ->
                AgentEvent.tryAdmit
                    settings.contentLimits
                    eventId
                    threadId
                    eventSource
                    EventKind.Continuation
                    (StateContent.content content)
                |> Result.mapError (fun failure -> AgentLoopFailure.EventPayload(sprintf "%A" failure))
                |> Result.bind (fun event ->
                    match eventPosition with
                    | None -> Error(AgentLoopFailure.EventPayload "continuation has no durable position")
                    | Some position ->
                        Ok(
                            Some
                                { id = EventId.toText eventId
                                  position = position
                                  historyPosition = None
                                  threadId = operation.threadId
                                  kind = EventKind.Continuation
                                  source = Codec.encode eventSource
                                  payloadDigest = PayloadDigest.compute (Codec.encode event)
                                  payload = Codec.encode event
                                  detailAvailable = true
                                  state = EventState.Ready
                                  createdAt = createdAt }
                        ))
            | _ -> Error AgentLoopFailure.InvalidAdapter

    let private observation
        id
        position
        operationId
        attemptNumber
        outcome
        payload
        createsEvent
        recordedAt
        : ObservationRow =
        { id = id
          position = position
          operationId = operationId
          attemptNumber = Some attemptNumber
          outcome = outcome
          payload = payload
          detailAvailable = true
          createsEvent = createsEvent
          recordedAt = recordedAt }

    let private observationId operationId (position: int64) =
        EventId.derive [ operationId; "observation"; position.ToString(CultureInfo.InvariantCulture) ]
        |> Result.map EventId.toText
        |> Result.mapError AgentLoopFailure.Identity

    let private finishModel storeHandle eventId modelId attemptNumber now outcome payload =
        AgentStore.nextPosition storeHandle
        |> store
        |> Result.bind (fun position ->
            observationId modelId position
            |> Result.bind (fun id ->
                AgentStore.recordModelObservation
                    storeHandle
                    eventId
                    now
                    (observation id position modelId attemptNumber outcome payload false now)
                |> store))

    let private processDecision
        settings
        storeHandle
        state
        event
        (request: StoredModelRequest)
        modelId
        attemptNumber
        evidence
        decision
        =
        let context = request.context
        let capabilities = ModelContext.capabilities context

        let refuse payload =
            finishModel
                storeHandle
                (event |> AgentEvent.id |> EventId.toText)
                modelId
                attemptNumber
                (settings.clock ())
                ObservationOutcome.Refused
                payload
            |> Result.map (fun () -> AgentLoopStep.RetryLater)

        match Transition.validate settings.viewLimits request.views event capabilities decision with
        | Error failure -> refuse (Codec.encode failure)
        | Ok transition ->
            let canceled = cancellationTargets transition

            match validCancellations storeHandle canceled with
            | Error failure -> Error failure
            | Ok false -> refuse (Utf8.encode "reminder cancellation target is not active")
            | Ok true ->
                let now = settings.clock ()

                let nextViews = ValidatedTransition.nextViews transition

                let nextState =
                    if nextViews = request.views then
                        Ok None
                    elif request.stateRevision.IsNone then
                        Error(AgentLoopFailure.Context "a thread-local context changed shared agent state")
                    else
                        state |> AgentState.withViews nextViews |> Some |> Ok

                let nextThread =
                    context
                    |> ModelContext.thread
                    |> ThreadContext.advance
                    |> Result.mapError AgentLoopFailure.Thread

                match resolveEffects now transition, nextState, nextThread with
                | Error failure, _, _ -> refuse (Codec.encode failure)
                | _, Error failure, _
                | _, _, Error failure -> Error failure
                | Ok resolvedEffects, Ok nextState, Ok nextThread ->
                    let eventId = event |> AgentEvent.id |> EventId.toText
                    let validatedEffects = resolvedEffects |> List.map fst
                    let effectCount = int64 validatedEffects.Length

                    let continuationCount =
                        if
                            validatedEffects
                            |> List.exists (
                                ValidatedEffect.effect
                                >> function
                                    | Effect.Continue _ -> true
                                    | _ -> false
                            )
                        then
                            1L
                        else
                            0L

                    let addedActiveOperations =
                        validatedEffects
                        |> List.filter (ValidatedEffect.effect >> reservesActiveOperation)
                        |> List.length

                    let addedReminders =
                        validatedEffects
                        |> List.filter (
                            ValidatedEffect.effect
                            >> function
                                | Effect.ScheduleReminder _ -> true
                                | _ -> false
                        )
                        |> List.length

                    match
                        AgentStore.decisionLimit
                            settings.workLimits
                            canceled.Length
                            addedActiveOperations
                            addedReminders
                            storeHandle
                        |> store
                    with
                    | Error failure -> Error failure
                    | Ok(Some limit) -> refuse (Utf8.encode (workLimitMessage limit))
                    | Ok None ->
                        AgentStore.reservePositions (1L + effectCount + continuationCount) storeHandle
                        |> store
                        |> Result.bind (fun firstPosition ->
                            let observationPosition = firstPosition
                            let firstEffectPosition = firstPosition + 1L

                            effectRows
                                eventId
                                (AgentEvent.thread event)
                                modelId
                                firstEffectPosition
                                now
                                resolvedEffects
                            |> Result.map (fun effects -> observationPosition, effects))
                        |> Result.bind (fun (observationPosition, effects) ->
                            let continuationPosition =
                                if continuationCount = 0L then
                                    None
                                else
                                    Some(observationPosition + 1L + effectCount)

                            continuationEvent settings now transition effects continuationPosition
                            |> Result.bind (fun continuation ->
                                observationId modelId observationPosition
                                |> Result.bind (fun id ->
                                    let modelObservation =
                                        observation
                                            id
                                            observationPosition
                                            modelId
                                            attemptNumber
                                            ObservationOutcome.Returned
                                            evidence
                                            false
                                            now

                                    match
                                        AgentStore.commitDecision
                                            storeHandle
                                            settings.workLimits
                                            (settings.decisionBlocker |> Option.map EventId.toText)
                                            eventId
                                            modelId
                                            request.stateRevision
                                            (nextState |> Option.map Codec.encode)
                                            (event |> AgentEvent.thread |> ThreadId.toText)
                                            request.threadRevision
                                            (Codec.encode nextThread)
                                            now
                                            modelObservation
                                            effects
                                            continuation
                                            canceled
                                            (transitionContentReferences transition)
                                            (transition
                                             |> ValidatedTransition.nextViews
                                             |> CurrentViews.evidenceReferences)
                                    with
                                    | Error failure -> Error(AgentLoopFailure.Store failure)
                                    | Ok DecisionCommitResult.Committed ->
                                        nextState
                                        |> Option.iter (fun value ->
                                            AgentViews.rebuildState storeHandle value |> ignore)

                                        Ok AgentLoopStep.EventProcessed
                                    | Ok(DecisionCommitResult.Rejected DecisionCommitRejection.StateChanged) ->
                                        refuse (Utf8.encode "agent state changed while the model was running")
                                    | Ok(DecisionCommitResult.Rejected DecisionCommitRejection.ThreadChanged) ->
                                        refuse (Utf8.encode "thread state changed while the model was running")
                                    | Ok(DecisionCommitResult.Rejected DecisionCommitRejection.ReminderChanged) ->
                                        refuse (Utf8.encode "reminder state changed while the model was running")
                                    | Ok(DecisionCommitResult.Rejected DecisionCommitRejection.DecisionBlocked) ->
                                        refuse (Utf8.encode "the model decision was stopped before commit")
                                    | Ok(DecisionCommitResult.Rejected DecisionCommitRejection.InvalidReference) ->
                                        refuse (Utf8.encode "the model decision contains an unavailable reference")
                                    | Ok(DecisionCommitResult.Rejected(DecisionCommitRejection.WorkLimit limit)) ->
                                        let message = workLimitMessage limit
                                        refuse (Utf8.encode message))))

    let private completeModel
        settings
        storeHandle
        state
        (eventRow: EventRow)
        event
        request
        modelId
        attemptNumber
        outcome
        =
        match outcome with
        | AgentModelResult.Decided(decision, evidence) ->
            processDecision settings storeHandle state event request modelId attemptNumber evidence decision
        | AgentModelResult.Refused evidence ->
            let now = settings.clock ()

            finishModel storeHandle eventRow.id modelId attemptNumber now ObservationOutcome.Refused evidence
            |> Result.map (fun () -> AgentLoopStep.RetryLater)
        | AgentModelResult.Failed evidence ->
            let now = settings.clock ()

            finishModel storeHandle eventRow.id modelId attemptNumber now ObservationOutcome.Failed evidence
            |> Result.map (fun () -> AgentLoopStep.RetryLater)
        | AgentModelResult.Unknown evidence ->
            let now = settings.clock ()

            finishModel storeHandle eventRow.id modelId attemptNumber now ObservationOutcome.Unknown evidence
            |> Result.map (fun () -> AgentLoopStep.RetryLater)

    let private invokeModel
        settings
        storeHandle
        state
        eventRow
        event
        (request: StoredModelRequest)
        (operation: OperationRow)
        attemptNumber
        (cancellation: CancellationToken)
        =
        task {
            let startedAt = settings.clock ()

            let attempt: AttemptRow =
                { operationId = operation.id
                  number = attemptNumber
                  adapter = settings.model.adapter
                  policy = AttemptPolicy.Repeatable
                  state = AttemptState.Running
                  startedAt = startedAt
                  completedAt = None }

            match AgentStore.startAttempt storeHandle attempt |> store with
            | Error failure -> return Error failure
            | Ok() ->
                use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                deadline.CancelAfter settings.modelAttemptTimeout

                let! outcome =
                    task {
                        try
                            let pending = settings.model.decide operation.id request.context deadline.Token
                            return! pending.WaitAsync(deadline.Token)
                        with
                        | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                            return AgentModelResult.Unknown(Utf8.encode "model attempt exceeded its time limit")
                        | failure -> return AgentModelResult.Unknown(Utf8.encode failure.Message)
                    }

                return
                    completeModel settings storeHandle state eventRow event request operation.id attemptNumber outcome
        }

    let private processEvent settings storeHandle (eventRow: EventRow) cancellation =
        task {
            match AgentStore.readState storeHandle |> store with
            | Error failure -> return Error failure
            | Ok stateRow ->
                match Codec.decode<AgentState> stateRow.payload with
                | Error failure -> return Error(AgentLoopFailure.StatePayload failure)
                | Ok state ->
                    match StoredPayload.event eventRow with
                    | Error failure -> return Error(AgentLoopFailure.EventPayload failure)
                    | Ok event ->
                        match settings.buildContext state event with
                        | Error failure -> return Error(AgentLoopFailure.Context failure)
                        | Ok snapshot ->
                            match AgentStore.nextPosition storeHandle |> store with
                            | Error failure -> return Error failure
                            | Ok position ->
                                match operationId eventRow.id position with
                                | Error failure -> return Error failure
                                | Ok modelId ->
                                    let createdAt = settings.clock ()

                                    let request: StoredModelRequest =
                                        { context = snapshot.context
                                          views = snapshot.views
                                          threadRevision = snapshot.threadRevision
                                          stateRevision =
                                            if snapshot.usesAgentViews then
                                                Some stateRow.revision
                                            else
                                                None }

                                    let modelOperation: OperationRow =
                                        { id = modelId
                                          position = position
                                          threadId = eventRow.threadId
                                          eventId = eventRow.id
                                          subjectId = None
                                          parentId = None
                                          parentPosition = None
                                          kind = OperationKind.Model
                                          payload = Codec.encode request
                                          detailAvailable = true
                                          state = OperationState.Ready
                                          dueAt = None
                                          createdAt = createdAt
                                          updatedAt = createdAt }

                                    match AgentStore.beginModel storeHandle eventRow.id modelOperation |> store with
                                    | Error failure -> return Error failure
                                    | Ok() ->
                                        return!
                                            invokeModel
                                                settings
                                                storeHandle
                                                state
                                                eventRow
                                                event
                                                request
                                                modelOperation
                                                1L
                                                cancellation
        }

    let private resumeModel settings storeHandle (operation: OperationRow) cancellation =
        task {
            match
                AgentStore.readState storeHandle |> store, AgentStore.readEvent storeHandle operation.eventId |> store
            with
            | Error failure, _
            | _, Error failure -> return Error failure
            | Ok stateRow, Ok eventRow ->
                match Codec.decode<AgentState> stateRow.payload, StoredPayload.event eventRow with
                | Error failure, _ -> return Error(AgentLoopFailure.StatePayload failure)
                | _, Error failure -> return Error(AgentLoopFailure.EventPayload failure)
                | Ok state, Ok event ->
                    match StoredPayload.modelRequest operation event with
                    | Error failure -> return Error(AgentLoopFailure.Context failure)
                    | Ok request ->
                        match AgentSession.readThreadVersion (AgentEvent.thread event) storeHandle with
                        | Error failure -> return Error(AgentLoopFailure.Context(sprintf "%A" failure))
                        | Ok None -> return Error(AgentLoopFailure.Context "the model thread is missing")
                        | Ok(Some(threadRevision, _)) when
                            threadRevision <> request.threadRevision
                            || (request.stateRevision |> Option.exists ((<>) stateRow.revision))
                            ->
                            match
                                AgentStore.discardStaleModel
                                    storeHandle
                                    operation.eventId
                                    operation.id
                                    (settings.clock ())
                                |> store
                            with
                            | Error failure -> return Error failure
                            | Ok() -> return Ok AgentLoopStep.RetryLater
                        | Ok(Some _) ->
                            match AgentStore.attemptsByOperation storeHandle operation.id |> store with
                            | Error failure -> return Error failure
                            | Ok attempts ->
                                return!
                                    invokeModel
                                        settings
                                        storeHandle
                                        state
                                        eventRow
                                        event
                                        request
                                        operation
                                        (int64 attempts.Length + 1L)
                                        cancellation
        }

    let private contentFromText (limits: ContentLimits) message =
        let create value =
            match ExactText.tryCreate limits.maxInlineUtf8Bytes value with
            | Error issue -> Error(sprintf "%A" issue)
            | Ok text ->
                StateContent.tryCreate limits [ AgentContent.Text text ]
                |> Result.mapError (sprintf "%A")

        match create message with
        | Ok content -> content
        | Error _ -> create "operation outcome is unknown" |> Result.defaultWith invalidOp

    let private contentFromException limits (failure: exn) =
        contentFromText
            limits
            (if String.IsNullOrWhiteSpace failure.Message then
                 failure.GetType().Name
             else
                 failure.Message)

    let private effectEvent contentLimits storeHandle (operation: OperationRow) position source content recordedAt =
        observationId operation.id position
        |> Result.bind (fun id ->
            match EventId.tryParse id, ThreadId.tryParse operation.threadId with
            | Ok eventId, Ok threadId ->
                AgentEvent.tryAdmit
                    contentLimits
                    eventId
                    threadId
                    source
                    EventKind.OperationChange
                    (StateContent.content content)
                |> Result.mapError (fun failure -> AgentLoopFailure.EventPayload(sprintf "%A" failure))
                |> Result.bind (fun event ->
                    AgentStore.nextPosition storeHandle
                    |> store
                    |> Result.map (fun eventPosition ->
                        { id = id
                          position = eventPosition
                          historyPosition = None
                          threadId = operation.threadId
                          kind = EventKind.OperationChange
                          source = Codec.encode source
                          payloadDigest = PayloadDigest.compute (Codec.encode event)
                          payload = Codec.encode event
                          detailAvailable = true
                          state = EventState.Ready
                          createdAt = recordedAt }))
            | _ -> Error AgentLoopFailure.InvalidAdapter)

    let private persistEffectResult
        (contentLimits: ContentLimits)
        (clock: unit -> int64)
        (storeHandle: AgentStore)
        (operation: OperationRow)
        (attempt: AttemptRow)
        (source: EventSource)
        (result: EffectResult)
        =
        let rec persist allowFallback current =
            let recordedAt = clock ()

            AgentStore.nextPosition storeHandle
            |> store
            |> Result.bind (fun position ->
                observationId operation.id position
                |> Result.bind (fun id ->
                    let outcome, content =
                        match current with
                        | EffectResult.Returned content -> ObservationOutcome.Returned, content
                        | EffectResult.Refused content -> ObservationOutcome.Refused, Some content
                        | EffectResult.Failed content -> ObservationOutcome.Failed, Some content
                        | EffectResult.Unknown content -> ObservationOutcome.Unknown, Some content

                    let record row references event =
                        match AgentStore.recordObservation storeHandle recordedAt row references event with
                        | Error { reason = AgentStoreFailure.InvalidReference } when allowFallback ->
                            persist
                                false
                                (EffectResult.Unknown(
                                    contentFromText contentLimits "operation result refers to unavailable content"
                                ))
                        | persisted -> persisted |> store |> Result.map (fun () -> outcome)

                    match content with
                    | None ->
                        observation
                            id
                            position
                            operation.id
                            attempt.number
                            outcome
                            (Codec.encode content)
                            false
                            recordedAt
                        |> fun row -> record row [] None
                    | Some eventContent ->
                        effectEvent contentLimits storeHandle operation position source eventContent recordedAt
                        |> Result.bind (fun eventRow ->
                            observation
                                id
                                position
                                operation.id
                                attempt.number
                                outcome
                                (Codec.encode content)
                                true
                                recordedAt
                            |> fun row -> record row (StateContent.references eventContent) (Some eventRow))))

        persist true result

    let private persistReconciliation
        (contentLimits: ContentLimits)
        (clock: unit -> int64)
        (storeHandle: AgentStore)
        (operation: OperationRow)
        (attempt: AttemptRow)
        (source: EventSource)
        (result: EffectResult)
        =
        let recordedAt = clock ()

        let outcome, content =
            match result with
            | EffectResult.Returned content -> ObservationOutcome.Returned, content
            | EffectResult.Refused content -> ObservationOutcome.Refused, Some content
            | EffectResult.Failed content -> ObservationOutcome.Failed, Some content
            | EffectResult.Unknown _ -> invalidArg "result" "an unknown result cannot settle reconciliation"

        let eventContent =
            content
            |> Option.defaultWith (fun () -> contentFromText contentLimits "the operation completed during recovery")

        AgentStore.nextPosition storeHandle
        |> store
        |> Result.bind (fun position ->
            effectEvent contentLimits storeHandle operation position source eventContent recordedAt
            |> Result.bind (fun eventRow ->
                observationId operation.id position
                |> Result.bind (fun id ->
                    let row =
                        observation
                            id
                            position
                            operation.id
                            attempt.number
                            outcome
                            (Codec.encode content)
                            true
                            recordedAt

                    match
                        AgentStore.recordReconciliation
                            storeHandle
                            recordedAt
                            row
                            (StateContent.references eventContent)
                            eventRow
                    with
                    | Error { reason = AgentStoreFailure.InvalidReference } -> Ok false
                    | persisted -> persisted |> store |> Result.map (fun () -> true))))

    let private processOperation settings storeHandle (operation: OperationRow) (cancellation: CancellationToken) =
        task {
            match StoredPayload.effect operation with
            | Error failure -> return Error(AgentLoopFailure.EffectPayload failure)
            | Ok effect ->
                match
                    settings.resolveEffect effect
                    |> Option.map (fun handler -> handler, effectSource handler.adapter)
                with
                | None -> return Error(AgentLoopFailure.MissingHandler(sprintf "%A" operation.kind))
                | Some(_, Error failure) -> return Error failure
                | Some(handler, Ok handlerSource) ->
                    let attempts = AgentStore.attemptsByOperation storeHandle operation.id |> store

                    match attempts with
                    | Error failure -> return Error failure
                    | Ok previous ->
                        let startedAt = settings.clock ()

                        let attempt: AttemptRow =
                            { operationId = operation.id
                              number = int64 previous.Length + 1L
                              adapter = handler.adapter
                              policy = handler.policy
                              state = AttemptState.Running
                              startedAt = startedAt
                              completedAt = None }

                        match AgentStore.startAttempt storeHandle attempt |> store with
                        | Error failure -> return Error failure
                        | Ok() ->
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            deadline.CancelAfter settings.operationAttemptTimeout

                            let! result =
                                task {
                                    try
                                        let pending = handler.execute operation.id effect deadline.Token
                                        return! pending.WaitAsync(deadline.Token)
                                    with
                                    | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                                        return
                                            EffectResult.Unknown(
                                                contentFromText
                                                    settings.contentLimits
                                                    "operation attempt exceeded its time limit"
                                            )
                                    | failure ->
                                        return EffectResult.Unknown(contentFromException settings.contentLimits failure)
                                }

                            return
                                persistEffectResult
                                    settings.contentLimits
                                    settings.clock
                                    storeHandle
                                    operation
                                    attempt
                                    handlerSource
                                    result
                                |> Result.map (fun outcome ->
                                    if
                                        outcome = ObservationOutcome.Unknown
                                        && handler.policy = AttemptPolicy.Repeatable
                                    then
                                        AgentLoopStep.RetryLater
                                    else
                                        AgentLoopStep.OperationProcessed)
        }

    let private recoverWhere
        includeOperation
        contentLimits
        clock
        (operationAttemptTimeout: TimeSpan)
        resolveEffect
        storeHandle
        (cancellation: CancellationToken)
        =
        let diagnostic =
            contentFromText contentLimits "the previous process stopped before recording this outcome"

        let recoverUnknown (operation: OperationRow) (attempt: AttemptRow) =
            AgentStore.nextPosition storeHandle
            |> store
            |> Result.bind (fun position ->
                observationId operation.id position
                |> Result.bind (fun id ->
                    let recoveredAt = clock ()

                    let nextState =
                        match attempt.policy with
                        | AttemptPolicy.Repeatable -> OperationState.Ready
                        | AttemptPolicy.AtMostOnce -> OperationState.Uncertain

                    let event =
                        if nextState = OperationState.Uncertain && operation.kind <> OperationKind.Model then
                            effectSource attempt.adapter
                            |> Result.bind (fun source ->
                                effectEvent
                                    contentLimits
                                    storeHandle
                                    operation
                                    position
                                    source
                                    diagnostic
                                    recoveredAt)
                            |> Result.map Some
                        else
                            Ok None

                    event
                    |> Result.bind (fun eventRow ->
                        let row =
                            observation
                                id
                                position
                                operation.id
                                attempt.number
                                ObservationOutcome.Unknown
                                (Codec.encode (Some diagnostic))
                                eventRow.IsSome
                                recoveredAt

                        AgentStore.recoverAttempt
                            storeHandle
                            recoveredAt
                            nextState
                            row
                            (StateContent.references diagnostic)
                            eventRow
                        |> store)))

        let tryRecover (operation: OperationRow) (attempt: AttemptRow) =
            task {
                if operation.kind = OperationKind.Model then
                    return Ok None
                else
                    match StoredPayload.effect operation with
                    | Error failure -> return Error(AgentLoopFailure.EffectPayload failure)
                    | Ok effect ->
                        match resolveEffect effect with
                        | Some handler when handler.adapter = attempt.adapter ->
                            match handler.recover with
                            | None -> return Ok None
                            | Some recover ->
                                use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                                deadline.CancelAfter operationAttemptTimeout

                                try
                                    let pending = recover operation.id effect deadline.Token
                                    let! result = pending.WaitAsync(deadline.Token)
                                    return Ok result
                                with
                                | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                                    return
                                        Ok(
                                            Some(
                                                EffectResult.Unknown(
                                                    contentFromText
                                                        contentLimits
                                                        "operation reconciliation exceeded its time limit"
                                                )
                                            )
                                        )
                                | failure ->
                                    return Ok(Some(EffectResult.Unknown(contentFromException contentLimits failure)))
                        | _ -> return Ok None
            }

        let rec recoverAll count (attempts: AttemptRow list) =
            task {
                match attempts with
                | [] -> return Ok count
                | attempt :: tail ->
                    match AgentStore.readOperation storeHandle attempt.operationId |> store with
                    | Error failure -> return Error failure
                    | Ok operation when not (includeOperation operation) -> return! recoverAll count tail
                    | Ok operation ->
                        match! tryRecover operation attempt with
                        | Error failure -> return Error failure
                        | Ok(Some result) ->
                            match effectSource attempt.adapter with
                            | Error failure -> return Error failure
                            | Ok source ->
                                match
                                    persistEffectResult contentLimits clock storeHandle operation attempt source result
                                with
                                | Error failure -> return Error failure
                                | Ok _ -> return! recoverAll (count + 1) tail
                        | Ok None ->
                            match recoverUnknown operation attempt with
                            | Error failure -> return Error failure
                            | Ok() -> return! recoverAll (count + 1) tail
            }

        let rec reconcileAll count (attempts: AttemptRow list) =
            task {
                match attempts with
                | [] -> return Ok count
                | attempt :: tail ->
                    match AgentStore.readOperation storeHandle attempt.operationId |> store with
                    | Error failure -> return Error failure
                    | Ok operation when not (includeOperation operation) -> return! reconcileAll count tail
                    | Ok operation ->
                        match! tryRecover operation attempt with
                        | Error failure -> return Error failure
                        | Ok None
                        | Ok(Some(EffectResult.Unknown _)) -> return! reconcileAll count tail
                        | Ok(Some result) ->
                            match effectSource attempt.adapter with
                            | Error failure -> return Error failure
                            | Ok source ->
                                match
                                    persistReconciliation
                                        contentLimits
                                        clock
                                        storeHandle
                                        operation
                                        attempt
                                        source
                                        result
                                with
                                | Error failure -> return Error failure
                                | Ok true -> return! reconcileAll (count + 1) tail
                                | Ok false -> return! reconcileAll count tail
            }

        task {
            match
                AgentStore.runningAttempts storeHandle |> store, AgentStore.uncertainAttempts storeHandle |> store
            with
            | Error failure, _
            | _, Error failure -> return Error failure
            | Ok running, Ok uncertain ->
                match! recoverAll 0 running with
                | Error failure -> return Error failure
                | Ok count -> return! reconcileAll count uncertain
        }

    let recoverModelAttempts contentLimits clock storeHandle cancellation =
        recoverWhere
            (fun operation -> operation.kind = OperationKind.Model)
            contentLimits
            clock
            Timeout.InfiniteTimeSpan
            (fun _ -> None)
            storeHandle
            cancellation

    let recover contentLimits clock operationAttemptTimeout resolveEffect storeHandle cancellation =
        recoverWhere (fun _ -> true) contentLimits clock operationAttemptTimeout resolveEffect storeHandle cancellation

    let private processReminder settings storeHandle now (operation: OperationRow) =
        let failure message =
            Error(AgentLoopFailure.EffectPayload message)

        match StoredPayload.effect operation with
        | Error error -> failure error
        | Ok(Effect.ScheduleReminder(request, content)) ->
            match operation.subjectId |> Option.map ReminderId.tryParse, ThreadId.tryParse operation.threadId with
            | None, _ -> failure "reminder operation has no reminder identity"
            | Some(Error error), _
            | _, Error error -> Error(AgentLoopFailure.Identity error)
            | Some(Ok _), Ok threadId ->
                ReminderSchedule.resolve (Instant operation.createdAt) request
                |> Result.mapError (fun error -> AgentLoopFailure.EffectPayload(sprintf "%A" error))
                |> Result.bind (fun schedule ->
                    AgentStore.observationCount storeHandle operation.id
                    |> store
                    |> Result.bind (fun delivered ->
                        if delivered = Int64.MaxValue then
                            failure "reminder occurrence sequence is exhausted"
                        else
                            let sequence = delivered + 1L

                            let following =
                                if sequence = Int64.MaxValue then
                                    Ok None
                                else
                                    ReminderSchedule.tryOccurrence schedule (sequence + 1L)

                            match ReminderSchedule.tryOccurrence schedule sequence, following with
                            | Error error, _
                            | _, Error error -> Error(AgentLoopFailure.EffectPayload(sprintf "%A" error))
                            | Ok None, _ -> failure "waiting reminder has no due occurrence"
                            | Ok(Some(Instant due)), Ok _ when operation.dueAt <> Some due || due > now ->
                                failure "reminder due state does not match its schedule"
                            | Ok(Some _), Ok next ->
                                let nextDue = next |> Option.map (fun (Instant value) -> value)

                                let eventId =
                                    EventId.derive
                                        [ operation.id; "reminder"; sequence.ToString(CultureInfo.InvariantCulture) ]
                                    |> Result.mapError AgentLoopFailure.Identity

                                let source = EventSource.tryCreate "clock" "reminder" None

                                match eventId, source with
                                | Ok id, Ok eventSource ->
                                    AgentEvent.tryAdmit
                                        settings.contentLimits
                                        id
                                        threadId
                                        eventSource
                                        EventKind.Reminder
                                        (StateContent.content content)
                                    |> Result.mapError (fun error ->
                                        AgentLoopFailure.EventPayload(sprintf "%A" error))
                                    |> Result.bind (fun event ->
                                        AgentStore.reservePositions 2L storeHandle
                                        |> store
                                        |> Result.bind (fun observationPosition ->
                                            let eventPosition = observationPosition + 1L

                                            observationId operation.id observationPosition
                                            |> Result.bind (fun id ->
                                                let eventRow: EventRow =
                                                    { id = EventId.toText (AgentEvent.id event)
                                                      position = eventPosition
                                                      historyPosition = None
                                                      threadId = operation.threadId
                                                      kind = EventKind.Reminder
                                                      source = Codec.encode eventSource
                                                      payloadDigest = PayloadDigest.compute (Codec.encode event)
                                                      payload = Codec.encode event
                                                      detailAvailable = true
                                                      state = EventState.Ready
                                                      createdAt = now }

                                                let observationRow: ObservationRow =
                                                    { id = id
                                                      position = observationPosition
                                                      operationId = operation.id
                                                      attemptNumber = None
                                                      outcome = ObservationOutcome.Notification
                                                      payload = Codec.encode (Some content)
                                                      detailAvailable = true
                                                      createsEvent = true
                                                      recordedAt = now }

                                                AgentStore.deliverReminder
                                                    storeHandle
                                                    now
                                                    nextDue
                                                    observationRow
                                                    (StateContent.references content)
                                                    eventRow
                                                |> store
                                                |> Result.map (fun () -> AgentLoopStep.OperationProcessed))))
                                | _ -> Error AgentLoopFailure.InvalidAdapter))
        | Ok _ -> failure "waiting operation is not a reminder"

    let private advanceClaimed settings storeHandle claimed cancellation =
        task {
            match claimed with
            | Error failure -> return Error failure
            | Ok(Some(AgentWork.Operation operation)) when operation.state = OperationState.Waiting ->
                let now = settings.clock ()
                return processReminder settings storeHandle now operation
            | Ok(Some(AgentWork.Operation operation)) when operation.kind = OperationKind.Model ->
                return! resumeModel settings storeHandle operation cancellation
            | Ok(Some(AgentWork.Operation operation)) ->
                return! processOperation settings storeHandle operation cancellation
            | Ok(Some(AgentWork.Event event)) -> return! processEvent settings storeHandle event cancellation
            | Ok None -> return Ok AgentLoopStep.Idle
        }

    let advance settings storeHandle cancellation =
        AgentStore.claimNextWork storeHandle (settings.clock ())
        |> store
        |> fun claimed -> advanceClaimed settings storeHandle claimed cancellation

    let advanceExcludingThreads settings storeHandle excludedThreadIds cancellation =
        AgentStore.claimNextWorkExcluding storeHandle excludedThreadIds (settings.clock ())
        |> store
        |> fun claimed -> advanceClaimed settings storeHandle claimed cancellation

    let advanceThread settings storeHandle thread cancellation =
        AgentStore.claimNextWorkInThread storeHandle (ThreadId.toText thread) (settings.clock ())
        |> store
        |> fun claimed -> advanceClaimed settings storeHandle claimed cancellation

    let advanceEffectInThread settings storeHandle thread cancellation =
        AgentStore.claimNextEffectInThread storeHandle (ThreadId.toText thread) (settings.clock ())
        |> store
        |> fun claimed -> advanceClaimed settings storeHandle claimed cancellation
