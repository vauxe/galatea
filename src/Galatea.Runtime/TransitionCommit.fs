namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type TransitionCommitFailure =
    | CallNotRecorded
    | PendingState of StateFailure
    | InvalidTransition of TransitionError
    | Retention of RetentionFailure
    | InvalidContentReference of ContentFailure
    | InvalidEvidenceReference of EvidenceRef
    | CapacityExhausted
    | ThreadPositionExhausted
    | CorruptStore of message: string
    | StorageFailure of message: string

type TransitionCommitError =
    { callId: ModelCallId
      eventId: EventId
      reason: TransitionCommitFailure }

module TransitionCommit =

    type private StoredCall =
        { context: ModelContext
          eventId: EventId
          totalCapacityUnits: int64
          responseReserveUnits: int64
          recoveryReserveUnits: int64
          reads: ContextReadSet }

    [<RequireQualifiedAccess>]
    type private TransitionDependencyFailure =
        | Retention of RetentionFailure
        | Content of ContentFailure
        | Evidence of EvidenceRef

    let private error callId eventId reason =
        Error
            { callId = callId
              eventId = eventId
              reason = reason }

    let private checkedAdd left right =
        if left < 0L || right < 0L || left > Int64.MaxValue - right then
            None
        else
            Some(left + right)

    let private parseReadTarget kind identity =
        let parsed parse value label =
            parse value
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored %s identity: %A" label failure))

        match kind with
        | "profile" when String.IsNullOrEmpty identity -> ContextCurrentRef.State CurrentStateRef.Profile
        | "goal" ->
            parsed GoalId.tryParse identity "goal"
            |> CurrentStateRef.Goal
            |> ContextCurrentRef.State
        | "memory" ->
            parsed MemoryItemId.tryParse identity "memory"
            |> CurrentStateRef.Memory
            |> ContextCurrentRef.State
        | "history" ->
            parsed HistoryId.tryParse identity "history"
            |> CurrentStateRef.History
            |> ContextCurrentRef.State
        | "thread" -> parsed ThreadId.tryParse identity "thread" |> ContextCurrentRef.Thread
        | "capabilities" -> parsed ThreadId.tryParse identity "thread" |> ContextCurrentRef.Capabilities
        | "required_open_operation" ->
            parsed ActionId.tryParse identity "action"
            |> RequiredContextRef.OpenOperation
            |> ContextCurrentRef.Required
        | "required_capability" ->
            parsed ProposalItemName.tryCreate identity "capability"
            |> RequiredContextRef.Capability
            |> ContextCurrentRef.Required
        | "required_limit" ->
            parsed ProposalItemName.tryCreate identity "limit"
            |> RequiredContextRef.Limit
            |> ContextCurrentRef.Required
        | _ -> invalidOp "stored model-context read target is invalid"

    let private loadRecordedReads (connection: SqliteConnection) (transaction: SqliteTransaction) callId expected =
        let maximum = expected |> ContextReadSet.values |> List.length
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT target_kind, target_identity, recorded_revision FROM model_context_reads WHERE call_id = @call_id ORDER BY target_kind, target_identity LIMIT @limit;"

        Rows.parameter command "@call_id" (ModelCallId.toText callId)
        Rows.parameter command "@limit" (int64 maximum + 1L)
        use reader = command.ExecuteReader()
        let reads = ResizeArray<ContextRead>()

        while reader.Read() do
            let target = parseReadTarget (reader.GetString(0)) (reader.GetString(1))

            let revision =
                Revision.tryCreate (reader.GetInt64(2))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored read revision: %A" failure))

            reads.Add(ContextRead.create target revision)

        ContextReadSet.tryCreate maximum (List.ofSeq reads)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored context read set: %A" failure))

    let private loadCall (connection: SqliteConnection) (transaction: SqliteTransaction) callId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT event_id, context_encoding, context_digest, context_byte_length, context_payload, status, total_capacity_units, response_reserve_units, recovery_reserve_units FROM model_calls WHERE call_id = @call_id;"

        Rows.parameter command "@call_id" (ModelCallId.toText callId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        elif not (String.Equals(reader.GetString(5), "recorded", StringComparison.Ordinal)) then
            None
        else
            let eventId =
                EventId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored call event: %A" failure))

            if not (String.Equals(reader.GetString(1), Codec.encoding, StringComparison.Ordinal)) then
                invalidOp "stored model context has an unsupported encoding"

            let digest = reader.GetString(2)
            let byteLength = reader.GetInt64(3)
            let totalCapacity = reader.GetInt64(6)
            let responseReserve = reader.GetInt64(7)
            let recoveryReserve = reader.GetInt64(8)

            if
                byteLength < 0L
                || byteLength > totalCapacity
                || byteLength > int64 Array.MaxLength
            then
                invalidOp "stored model context exceeds its recorded capacity"

            let payload = reader.GetFieldValue<byte[]>(4)

            if reader.Read() then
                invalidOp "a model call identity has duplicate rows"

            reader.Close()

            if
                payload.LongLength <> byteLength
                || not (String.Equals(Codec.digest payload, digest, StringComparison.Ordinal))
            then
                invalidOp "stored model context does not match its digest"

            let context =
                match Codec.decode<ModelContext> payload with
                | Ok value when not (isNull (box value)) -> value
                | Ok _ -> invalidOp "stored model context is null"
                | Error failure -> invalidOp ("stored model context cannot be decoded: " + failure)

            if AgentEvent.id (ModelContext.event context) <> eventId then
                invalidOp "stored model context names another event"

            let expectedReads = ModelContext.currentReadSet context
            let reads = loadRecordedReads connection transaction callId expectedReads

            if reads <> expectedReads then
                invalidOp "stored relational reads do not match the exact model context"

            Some
                { context = context
                  eventId = eventId
                  totalCapacityUnits = totalCapacity
                  responseReserveUnits = responseReserve
                  recoveryReserveUnits = recoveryReserve
                  reads = reads }

    let private currentReads (connection: SqliteConnection) (transaction: SqliteTransaction) recorded =
        recorded
        |> ContextReadSet.values
        |> List.choose (fun (target, _) ->
            State.currentRevision connection transaction target
            |> Option.map (ContextRead.create target))
        |> fun reads ->
            ContextReadSet.tryCreate (List.length reads) reads
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid current read set: %A" failure))

    let private exactCurrentInputs connection transaction context =
        let capabilities = ModelContext.capabilities context

        let capabilityTarget =
            ContextCurrentRef.Capabilities(ThreadContext.id (ModelContext.thread context))

        CurrentInputs.matches
            connection
            transaction
            capabilityTarget
            (ContextCapabilities.revision capabilities)
            (capabilities |> ContextCapabilities.values |> CurrentInputs.capabilitiesDigest)
        && (ModelContext.requiredItems context
            |> List.forall (fun item ->
                CurrentInputs.matches
                    connection
                    transaction
                    (ContextCurrentRef.Required(RequiredContextItem.reference item))
                    (RequiredContextItem.revision item)
                    (CurrentInputs.requiredItemDigest item)))

    let private retainedResponseUnits
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        callId
        maximumBytes
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT status, response_digest, response_byte_length, response_payload FROM model_attempts WHERE call_id = @call_id;"

        Rows.parameter command "@call_id" (ModelCallId.toText callId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            0L
        elif not (String.Equals(reader.GetString(0), "returned", StringComparison.Ordinal)) then
            invalidOp "a model proposal exists without a returned model response"
        else
            let digest = reader.GetString(1)
            let byteLength = reader.GetInt64(2)

            if
                byteLength < 0L
                || byteLength > maximumBytes
                || byteLength > int64 Array.MaxLength
            then
                invalidOp "stored model response exceeds its recorded capacity"

            let response = reader.GetFieldValue<byte[]>(3)

            if
                response.LongLength <> byteLength
                || not (String.Equals(Codec.digest response, digest, StringComparison.Ordinal))
            then
                invalidOp "stored model response does not match its digest"

            if reader.Read() then
                invalidOp "a model call has duplicate attempts"

            byteLength

    let private actionContent intent =
        match intent with
        | ActionIntent.Reply content
        | ActionIntent.InternalContinuation content -> content
        | ActionIntent.ToolCall request -> ToolRequest.input request

    let private validateTransitionContent connection transaction limits agent transition =
        let views = ValidatedTransition.nextViews transition

        let contents =
            [ yield views |> CurrentViews.profile |> Profile.content
              yield! views |> CurrentViews.goals |> List.map Goal.content
              yield! views |> CurrentViews.memories |> List.map (Memory.body >> MemoryBody.content)

              for action in ValidatedTransition.actions transition do
                  yield action |> ValidatedAction.intent |> actionContent ]

        let rec validate =
            function
            | [] -> Ok()
            | head :: tail ->
                match State.validateStateContent limits agent connection transaction head with
                | Error failure -> Error failure
                | Ok() -> validate tail

        validate contents

    let private evidenceReferences transition =
        let views = ValidatedTransition.nextViews transition

        [ for goal in CurrentViews.goals views do
              match goal |> Goal.status |> GoalStatus.evidence with
              | Some evidence -> yield! Evidence.references evidence
              | None -> ()

          for memory in CurrentViews.memories views do
              yield! memory |> Memory.body |> MemoryBody.evidence |> Evidence.references ]
        |> List.distinct

    let private evidenceExists (connection: SqliteConnection) (transaction: SqliteTransaction) reference =
        let sql, parameter =
            match reference with
            | EvidenceRef.Event id ->
                "SELECT EXISTS(SELECT 1 FROM events WHERE event_id = @reference);", box (EventId.toText id)
            | EvidenceRef.History id ->
                "SELECT EXISTS(SELECT 1 FROM history WHERE history_id = @reference AND detail_kind <> 'unavailable');",
                box (HistoryId.toText id)
            | EvidenceRef.Content digest ->
                "SELECT EXISTS(SELECT 1 FROM content_objects WHERE digest = @reference);",
                box (ContentDigest.toText digest)

        Rows.scalarInt64 connection transaction sql [ "@reference", parameter ] = 1L

    let private validateTransitionEvidence connection transaction transition =
        transition
        |> evidenceReferences
        |> List.tryFind (not << evidenceExists connection transaction)
        |> function
            | Some reference -> Error reference
            | None -> Ok()

    let private nextThread current =
        match Revision.next (ThreadContext.revision current) with
        | Error _ -> None
        | Ok nextRevision ->
            let position = ThreadContext.position current |> EventPosition.toInt64

            if position = Int64.MaxValue then
                None
            else
                EventPosition.tryCreate (position + 1L)
                |> Result.toOption
                |> Option.map (fun nextPosition ->
                    ThreadContext.create
                        (ThreadContext.id current)
                        nextRevision
                        nextPosition
                        (ThreadContext.workingDirectory current))

    let private emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid empty candidate page: %A" failure))

    let private nextMinimum context nextViews nextThread actions =
        let actionItems =
            actions
            |> List.map (fun action ->
                RequiredContextItem.create
                    (RequiredContextRef.OpenOperation(ValidatedAction.id action))
                    Revision.initial
                    (action |> ValidatedAction.intent |> actionContent))

        let requiredItems = ModelContext.requiredItems context @ actionItems
        let policy = ModelContext.policy context

        let pages = policy |> SelectionPolicy.kinds |> List.map emptyPage

        ContextRequest.tryCreate
            (List.length requiredItems)
            (ModelContext.decision context)
            (ModelContext.proposalFormat context)
            nextThread
            nextViews
            (ModelContext.event context)
            (ModelContext.capabilities context)
            requiredItems
            policy
            pages
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid next context request: %A" failure))
        |> Context.minimumRequiredUnits
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid next minimum context: %A" failure))
        |> ContextUnits.toInt64

    let private closeRejected
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        callId
        closedAt
        rejection
        stored
        retainedResultUnits
        =
        ModelCall.rejectInTransaction
            connection
            transaction
            callId
            closedAt
            rejection
            stored.responseReserveUnits
            stored.recoveryReserveUnits
            retainedResultUnits

    let commit limits committedAt call proposal =
        let callId = ModelCall.id call

        let handleEventId = call |> ModelCall.context |> ModelContext.event |> AgentEvent.id

        try
            use connection =
                Store.openConnection SqliteOpenMode.ReadWrite (call |> ModelCall.agent |> Agent.store)

            use transaction = connection.BeginTransaction(false)

            match loadCall connection transaction callId with
            | None -> error callId handleEventId TransitionCommitFailure.CallNotRecorded
            | Some stored ->
                let eventId = stored.eventId

                let responseUnits =
                    retainedResponseUnits connection transaction callId stored.responseReserveUnits

                match State.loadInTransaction limits (ModelCall.agent call) connection transaction eventId with
                | Error failure -> error callId eventId (TransitionCommitFailure.PendingState failure)
                | Ok pending ->
                    let current = currentReads connection transaction stored.reads

                    let validation =
                        Transition.validate
                            (StateLimits.currentViews limits)
                            (PendingState.views pending)
                            current
                            (PendingState.event pending)
                            stored.reads
                            (stored.context |> ModelContext.capabilities |> ContextCapabilities.values)
                            proposal

                    match validation with
                    | Error failure ->
                        closeRejected
                            connection
                            transaction
                            callId
                            committedAt
                            "invalid transition"
                            stored
                            responseUnits

                        transaction.Commit()
                        error callId eventId (TransitionCommitFailure.InvalidTransition failure)
                    | Ok _ when not (exactCurrentInputs connection transaction stored.context) ->
                        invalidOp "a current input changed without advancing its revision"
                    | Ok transition ->
                        let retained =
                            Retention.validateInTransaction
                                connection
                                transaction
                                callId
                                eventId
                                (ValidatedTransition.nextViews transition)
                                transition
                            |> Result.mapError TransitionDependencyFailure.Retention
                            |> Result.bind (fun () ->
                                validateTransitionContent
                                    connection
                                    transaction
                                    limits
                                    (ModelCall.agent call)
                                    transition
                                |> Result.mapError TransitionDependencyFailure.Content)
                            |> Result.bind (fun () ->
                                validateTransitionEvidence connection transaction transition
                                |> Result.mapError TransitionDependencyFailure.Evidence)

                        match retained with
                        | Error(TransitionDependencyFailure.Retention failure) ->
                            closeRejected
                                connection
                                transaction
                                callId
                                committedAt
                                "retention dependency"
                                stored
                                responseUnits

                            transaction.Commit()
                            error callId eventId (TransitionCommitFailure.Retention failure)
                        | Error(TransitionDependencyFailure.Content failure) ->
                            closeRejected
                                connection
                                transaction
                                callId
                                committedAt
                                "invalid content reference"
                                stored
                                responseUnits

                            transaction.Commit()
                            error callId eventId (TransitionCommitFailure.InvalidContentReference failure)
                        | Error(TransitionDependencyFailure.Evidence reference) ->
                            closeRejected
                                connection
                                transaction
                                callId
                                committedAt
                                "invalid evidence reference"
                                stored
                                responseUnits

                            transaction.Commit()
                            error callId eventId (TransitionCommitFailure.InvalidEvidenceReference reference)
                        | Ok() ->
                            match nextThread (PendingState.thread pending) with
                            | None ->
                                closeRejected
                                    connection
                                    transaction
                                    callId
                                    committedAt
                                    "thread position exhausted"
                                    stored
                                    responseUnits

                                transaction.Commit()
                                error callId eventId TransitionCommitFailure.ThreadPositionExhausted
                            | Some nextThreadValue ->
                                let proposalPayload = Codec.encode proposal

                                let transitionUnits =
                                    checkedAdd responseUnits proposalPayload.LongLength
                                    |> Option.defaultWith (fun () -> invalidOp "transition accounting overflowed")
                                    |> max 1L

                                let minimum =
                                    nextMinimum
                                        stored.context
                                        (ValidatedTransition.nextViews transition)
                                        nextThreadValue
                                        (ValidatedTransition.actions transition)

                                let openReserve = stored.responseReserveUnits + stored.recoveryReserveUnits

                                let actualUsed =
                                    Rows.scalarInt64
                                        connection
                                        transaction
                                        "SELECT ordinary_admission_units + retained_record_units + open_reserve_units FROM resource_usage WHERE singleton = 1;"
                                        []

                                let currentProtected =
                                    Rows.scalarInt64
                                        connection
                                        transaction
                                        "SELECT protected_reserve_units FROM resource_usage WHERE singleton = 1;"
                                        []

                                let finalActual =
                                    if actualUsed < openReserve then
                                        None
                                    else
                                        checkedAdd (actualUsed - openReserve) transitionUnits

                                let nextRequired =
                                    checkedAdd minimum stored.responseReserveUnits
                                    |> Option.bind (fun units -> checkedAdd units stored.recoveryReserveUnits)

                                match finalActual, nextRequired with
                                | Some finalActual, Some nextRequired when
                                    transitionUnits <= stored.responseReserveUnits
                                    && finalActual <= stored.totalCapacityUnits
                                    && max currentProtected nextRequired <= stored.totalCapacityUnits - finalActual
                                    ->
                                    let accepted =
                                        TransitionRecords.persist
                                            connection
                                            transaction
                                            limits
                                            (ModelCall.agent call)
                                            callId
                                            stored.responseReserveUnits
                                            stored.recoveryReserveUnits
                                            pending
                                            nextThreadValue
                                            committedAt
                                            proposalPayload
                                            transitionUnits
                                            (max currentProtected nextRequired)
                                            transition

                                    transaction.Commit()
                                    StateProjection.rebuild limits (ModelCall.agent call) |> ignore
                                    Ok accepted
                                | _ ->
                                    closeRejected
                                        connection
                                        transaction
                                        callId
                                        committedAt
                                        "capacity exhausted"
                                        stored
                                        responseUnits

                                    transaction.Commit()
                                    error callId eventId TransitionCommitFailure.CapacityExhausted
        with
        | :? InvalidOperationException as failure ->
            error callId handleEventId (TransitionCommitFailure.CorruptStore failure.Message)
        | :? SqliteException as failure ->
            error callId handleEventId (TransitionCommitFailure.StorageFailure failure.Message)
        | :? IOException as failure ->
            error callId handleEventId (TransitionCommitFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure ->
            error callId handleEventId (TransitionCommitFailure.StorageFailure failure.Message)
