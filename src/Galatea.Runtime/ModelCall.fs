namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<Struct>]
type ModelCallId = private ModelCallId of string

module ModelCallId =
    let internal fromEvent eventId attemptNumber =
        Canonical.modelCallIdentity eventId attemptNumber |> ModelCallId

    let tryParse (value: string) =
        if
            isNull value
            || value.Length <> 69
            || not (value.StartsWith("call_", StringComparison.Ordinal))
        then
            Error IdentityError.InvalidFormat
        else
            match ContentDigest.tryParse (value.Substring 5) with
            | Error _ -> Error IdentityError.InvalidFormat
            | Ok _ -> Ok(ModelCallId value)

    let toText (ModelCallId value) = value

[<RequireQualifiedAccess>]
type ModelCallCapacityError = Invalid

type ModelCallCapacity =
    private
        { unitsValue: int64
          resourcesValue: ModelResourceLimits }

module ModelCallCapacity =
    let tryCreate value resources =
        if value < 0L then
            Error ModelCallCapacityError.Invalid
        else
            Ok
                { unitsValue = value
                  resourcesValue = resources }

    let internal units capacity = capacity.unitsValue
    let internal resources capacity = capacity.resourcesValue

[<RequireQualifiedAccess>]
type ModelCallDisposition =
    | Created
    | Existing

[<RequireQualifiedAccess>]
type ModelCallFailure =
    | InvalidContext
    | ContextConflict
    | EventNotNext
    | CapacityExhausted
    | AttemptLimitExhausted
    | ResourceExhausted of ResourceKind
    | Missing
    | NotRecorded
    | PendingState of StateFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type ModelCallError =
    { callId: ModelCallId option
      eventId: EventId option
      reason: ModelCallFailure }

exception private ModelCallAbort of ModelCallError

type ModelCall =
    private
        { idValue: ModelCallId
          agentValue: Agent
          contextValue: ModelContext
          totalCapacityUnitsValue: int64
          responseReserveUnitsValue: int64
          recoveryReserveUnitsValue: int64
          maximumAttemptMillisecondsValue: int64 }

type ModelCallRecord = private ModelCallRecord of ModelCall * ModelCallDisposition

module ModelCallRecord =
    let call (ModelCallRecord(call, _)) = call
    let disposition (ModelCallRecord(_, disposition)) = disposition

module ModelCall =

    let id call = call.idValue
    let context call = call.contextValue
    let internal agent call = call.agentValue
    let internal totalCapacityUnits call = call.totalCapacityUnitsValue
    let internal responseReserveUnits call = call.responseReserveUnitsValue
    let internal recoveryReserveUnits call = call.recoveryReserveUnitsValue
    let internal maximumAttemptMilliseconds call = call.maximumAttemptMillisecondsValue

    let private error callId eventId reason =
        Error
            { callId = callId
              eventId = eventId
              reason = reason }

    let private abort callId eventId reason =
        raise (
            ModelCallAbort
                { callId = callId
                  eventId = eventId
                  reason = reason }
        )

    let private contextReadKey =
        function
        | ContextCurrentRef.State CurrentStateRef.Profile -> "profile", ""
        | ContextCurrentRef.State(CurrentStateRef.Goal id) -> "goal", GoalId.toText id
        | ContextCurrentRef.State(CurrentStateRef.Memory id) -> "memory", MemoryItemId.toText id
        | ContextCurrentRef.State(CurrentStateRef.History id) -> "history", HistoryId.toText id
        | ContextCurrentRef.Thread id -> "thread", ThreadId.toText id
        | ContextCurrentRef.Capabilities id -> "capabilities", ThreadId.toText id
        | ContextCurrentRef.Required(RequiredContextRef.OpenOperation id) ->
            "required_open_operation", ActionId.toText id
        | ContextCurrentRef.Required(RequiredContextRef.Capability name) ->
            "required_capability", ProposalItemName.value name
        | ContextCurrentRef.Required(RequiredContextRef.Limit name) -> "required_limit", ProposalItemName.value name

    let private checkedAdd left right =
        if left < 0L || right < 0L || left > Int64.MaxValue - right then
            None
        else
            Some(left + right)

    let internal rejectInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        callId
        closedAt
        rejection
        responseReserveUnits
        recoveryReserveUnits
        retainedResultUnits
        =
        let openReserve =
            checkedAdd responseReserveUnits recoveryReserveUnits
            |> Option.defaultWith (fun () -> invalidOp "model-call reserve overflowed")

        if retainedResultUnits < 0L || retainedResultUnits > openReserve then
            invalidOp "model-call result exceeds its reserved capacity"

        let (Instant closedAtValue) = closedAt

        let closed =
            Rows.execute
                connection
                transaction
                "UPDATE model_calls SET status = 'rejected', closed_at = @closed_at, rejection = @rejection WHERE call_id = @call_id AND status = 'recorded';"
                [ "@closed_at", box closedAtValue
                  "@rejection", box rejection
                  "@call_id", box (ModelCallId.toText callId) ]

        if closed <> 1 then
            invalidOp "recorded model call could not be rejected"

        let retainedLimit = Int64.MaxValue - retainedResultUnits

        let released =
            Rows.execute
                connection
                transaction
                "UPDATE resource_usage SET retained_record_units = retained_record_units + @retained_result, open_reserve_units = open_reserve_units - @reserve WHERE singleton = 1 AND retained_record_units <= @retained_limit AND open_reserve_units >= @reserve;"
                [ "@retained_result", box retainedResultUnits
                  "@retained_limit", box retainedLimit
                  "@reserve", box openReserve ]

        if released <> 1 then
            invalidOp "model-call reserve could not be released"

    let private contextUnits context =
        context
        |> ModelContext.accounting
        |> ContextAccounting.totalContextUnits
        |> ContextUnits.toInt64

    let private minimumContextUnits context =
        context
        |> ModelContext.accounting
        |> ContextAccounting.minimumContextUnits
        |> ContextUnits.toInt64

    let private reserves context =
        let accounting = ModelContext.accounting context

        accounting |> ContextAccounting.responseReserve |> ContextUnits.toInt64,
        accounting |> ContextAccounting.recoveryReserve |> ContextUnits.toInt64

    let private contextStateMatches pending context =
        let views = PendingState.views pending

        let currentGoalHeaders = views |> CurrentViews.goals |> List.map GoalHeader.ofGoal

        PendingState.event pending = ModelContext.event context
        && PendingState.thread pending = ModelContext.thread context
        && CurrentViews.profile views = ModelContext.profile context
        && currentGoalHeaders = ModelContext.goals context

    let private candidateMatches (connection: SqliteConnection) (transaction: SqliteTransaction) limits agent views =
        function
        | ContextCandidate.Goal goal -> CurrentViews.findGoal (Goal.id goal) views = Some goal
        | ContextCandidate.Memory memory -> CurrentViews.findMemory (Memory.id memory) views = Some memory
        | ContextCandidate.History history ->
            (State.loadHistoryInTransaction limits agent connection transaction (HistoryCandidate.id history)) = Some
                history

    let private validateContextContents
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        limits
        agent
        context
        =
        let stateContents =
            [ yield ModelContext.decision context
              yield ModelContext.proposalFormat context

              for item in ModelContext.requiredItems context do
                  yield RequiredContextItem.content item ]

        let rec validate =
            function
            | [] -> true
            | head :: tail ->
                match State.validateStateContent limits agent connection transaction head with
                | Ok() -> validate tail
                | Error _ -> false

        validate stateContents

    let private persistExternalInputs connection transaction context =
        let capabilities = ModelContext.capabilities context

        let capabilityTarget =
            ContextCurrentRef.Capabilities(ThreadContext.id (ModelContext.thread context))

        let capabilityDigest =
            capabilities |> ContextCapabilities.values |> CurrentInputs.capabilitiesDigest

        if
            not (
                CurrentInputs.persistExact
                    connection
                    transaction
                    capabilityTarget
                    (ContextCapabilities.revision capabilities)
                    capabilityDigest
            )
        then
            false
        else
            let rec persist =
                function
                | [] -> true
                | item :: tail ->
                    let target = ContextCurrentRef.Required(RequiredContextItem.reference item)
                    let digest = CurrentInputs.requiredItemDigest item

                    CurrentInputs.persistExact connection transaction target (RequiredContextItem.revision item) digest
                    && persist tail

            persist (ModelContext.requiredItems context)

    let private readSetMatches connection transaction context =
        let rec validate =
            function
            | [] -> true
            | (target, recorded) :: tail ->
                State.currentRevision connection transaction target = Some recorded
                && validate tail

        context |> ModelContext.currentReadSet |> ContextReadSet.values |> validate

    let private validateContext connection transaction limits agent pending context =
        let views = PendingState.views pending

        contextStateMatches pending context
        && validateContextContents connection transaction limits agent context
        && (ModelContext.selectedCandidates context
            |> List.forall (candidateMatches connection transaction limits agent views))
        && persistExternalInputs connection transaction context
        && readSetMatches connection transaction context

    let private isNextPendingEvent (connection: SqliteConnection) (transaction: SqliteTransaction) threadId eventId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT event_id FROM events WHERE thread_id = @thread_id AND status = 'pending' ORDER BY admission_position LIMIT 1;"

        Rows.parameter command "@thread_id" (ThreadId.toText threadId)

        match command.ExecuteScalar() with
        | :? string as next -> String.Equals(next, EventId.toText eventId, StringComparison.Ordinal)
        | _ -> invalidOp "a pending event has no thread FIFO head"

    let private toCall agent id totalCapacity responseReserve recoveryReserve maximumAttemptMilliseconds context =
        { idValue = id
          agentValue = agent
          contextValue = context
          totalCapacityUnitsValue = totalCapacity
          responseReserveUnitsValue = responseReserve
          recoveryReserveUnitsValue = recoveryReserve
          maximumAttemptMillisecondsValue = maximumAttemptMilliseconds }

    let private loadPayload (reader: SqliteDataReader) payloadIndex digestIndex lengthIndex maximumBytes =
        let byteLength = reader.GetInt64(lengthIndex)

        if
            byteLength < 0L
            || byteLength > maximumBytes
            || byteLength > int64 Array.MaxLength
        then
            invalidOp "stored model context exceeds its recorded capacity"

        let payload = reader.GetFieldValue<byte[]>(payloadIndex)
        let digest = reader.GetString(digestIndex)

        if
            payload.LongLength <> byteLength
            || not (String.Equals(Codec.digest payload, digest, StringComparison.Ordinal))
        then
            invalidOp "stored model context does not match its digest"

        match Codec.decode<ModelContext> payload with
        | Error failure -> invalidOp ("stored model context cannot be decoded: " + failure)
        | Ok context when isNull (box context) -> invalidOp "stored model context is null"
        | Ok context -> context

    let private existingRecorded
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        agent
        eventId
        (payload: byte[])
        payloadDigest
        totalCapacity
        responseReserve
        recoveryReserve
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT call_id, context_payload, context_digest, context_byte_length, total_capacity_units, response_reserve_units, recovery_reserve_units FROM model_calls WHERE event_id = @event_id AND status = 'recorded';"

        Rows.parameter command "@event_id" (EventId.toText eventId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let id =
                ModelCallId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored call identity: %A" failure))

            let storedDigest = reader.GetString(2)
            let storedLength = reader.GetInt64(3)
            let storedTotal = reader.GetInt64(4)
            let storedResponse = reader.GetInt64(5)
            let storedRecovery = reader.GetInt64(6)

            let metadataMatches =
                storedLength = payload.LongLength
                && String.Equals(storedDigest, payloadDigest, StringComparison.Ordinal)
                && storedTotal = totalCapacity
                && storedResponse = responseReserve
                && storedRecovery = recoveryReserve

            let storedPayload =
                if metadataMatches then
                    reader.GetFieldValue<byte[]>(1)
                else
                    Array.empty

            if reader.Read() then
                invalidOp "an event has multiple recorded calls"

            reader.Close()

            if metadataMatches && storedPayload = payload then
                let context =
                    match Codec.decode<ModelContext> storedPayload with
                    | Ok value when not (isNull (box value)) -> value
                    | Ok _ -> invalidOp "stored model context is null"
                    | Error failure -> invalidOp ("stored model context cannot be decoded: " + failure)

                Some(
                    Ok(
                        ModelCallRecord(
                            toCall
                                agent
                                id
                                storedTotal
                                storedResponse
                                storedRecovery
                                (ResourceLedger.maximumModelTimeInTransaction
                                    connection
                                    transaction
                                    (ModelCallId.toText id))
                                context,
                            ModelCallDisposition.Existing
                        )
                    )
                )
            else
                Some(error (Some id) (Some eventId) ModelCallFailure.ContextConflict)

    let record limits capacity agent recordedAt context =
        let eventId = context |> ModelContext.event |> AgentEvent.id
        let totalCapacity = ModelCallCapacity.units capacity
        let resourceLimits = ModelCallCapacity.resources capacity
        let payload = Codec.encode context
        let payloadDigest = Codec.digest payload
        let responseReserve, recoveryReserve = reserves context

        try
            use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

            use transaction = connection.BeginTransaction(false)

            match
                existingRecorded
                    connection
                    transaction
                    agent
                    eventId
                    payload
                    payloadDigest
                    totalCapacity
                    responseReserve
                    recoveryReserve
            with
            | Some result ->
                transaction.Commit()
                result
            | None ->
                match State.loadInTransaction limits agent connection transaction eventId with
                | Error failure -> error None (Some eventId) (ModelCallFailure.PendingState failure)
                | Ok pending when
                    not (
                        isNextPendingEvent
                            connection
                            transaction
                            (pending |> PendingState.thread |> ThreadContext.id)
                            eventId
                    )
                    ->
                    error None (Some eventId) ModelCallFailure.EventNotNext
                | Ok pending when not (validateContext connection transaction limits agent pending context) ->
                    error None (Some eventId) ModelCallFailure.InvalidContext
                | Ok pending ->
                    let threadId = pending |> PendingState.thread |> ThreadContext.id

                    let attemptNumber =
                        Rows.scalarInt64
                            connection
                            transaction
                            "SELECT COALESCE(MAX(attempt_number), 0) + 1 FROM model_calls WHERE event_id = @event_id;"
                            [ "@event_id", box (EventId.toText eventId) ]

                    if attemptNumber < 1L then
                        invalidOp "model-call attempt identity is exhausted"

                    if attemptNumber > ModelResourceLimits.maximumAttemptsPerEvent resourceLimits then
                        abort None (Some eventId) ModelCallFailure.AttemptLimitExhausted

                    let id = ModelCallId.fromEvent eventId attemptNumber
                    let recordedUnits = contextUnits context

                    let openReserve = checkedAdd responseReserve recoveryReserve

                    let addedActual = openReserve |> Option.bind (checkedAdd recordedUnits)

                    let protectedRequired =
                        openReserve |> Option.bind (checkedAdd (minimumContextUnits context))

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

                    let required =
                        match addedActual, protectedRequired with
                        | Some added, Some nextProtected ->
                            checkedAdd actualUsed added
                            |> Option.bind (fun actual -> checkedAdd actual (max currentProtected nextProtected))
                        | _ -> None

                    match required, openReserve, protectedRequired with
                    | Some required, Some openReserve, Some protectedRequired when required <= totalCapacity ->
                        let (Instant recordedAtValue) = recordedAt

                        match
                            ResourceLedger.reserveModelInTransaction
                                connection
                                transaction
                                (ModelCallId.toText id)
                                recordedUnits
                                attemptNumber
                                resourceLimits
                                recordedAt
                        with
                        | Error failure ->
                            match failure.reason with
                            | ResourceFailure.Exhausted kind ->
                                abort (Some id) (Some eventId) (ModelCallFailure.ResourceExhausted kind)
                            | other -> invalidOp (sprintf "model resource reservation failed: %A" other)
                        | Ok() -> ()

                        Rows.execute
                            connection
                            transaction
                            "INSERT INTO model_calls(call_id, event_id, thread_id, attempt_number, context_encoding, context_digest, context_byte_length, context_payload, recorded_at, status, closed_at, rejection, total_capacity_units, response_reserve_units, recovery_reserve_units) VALUES (@call_id, @event_id, @thread_id, @attempt_number, @encoding, @digest, @byte_length, @payload, @recorded_at, 'recorded', NULL, NULL, @total_capacity, @response_reserve, @recovery_reserve);"
                            [ "@call_id", box (ModelCallId.toText id)
                              "@event_id", box (EventId.toText eventId)
                              "@thread_id", box (ThreadId.toText threadId)
                              "@attempt_number", box attemptNumber
                              "@encoding", box Codec.encoding
                              "@digest", box payloadDigest
                              "@byte_length", box payload.LongLength
                              "@payload", box payload
                              "@recorded_at", box recordedAtValue
                              "@total_capacity", box totalCapacity
                              "@response_reserve", box responseReserve
                              "@recovery_reserve", box recoveryReserve ]
                        |> ignore

                        context
                        |> ModelContext.currentReadSet
                        |> ContextReadSet.values
                        |> List.iter (fun (target, recordedRevision) ->
                            let kind, identity = contextReadKey target

                            Rows.execute
                                connection
                                transaction
                                "INSERT INTO model_context_reads(call_id, target_kind, target_identity, recorded_revision) VALUES (@call_id, @kind, @identity, @revision);"
                                [ "@call_id", box (ModelCallId.toText id)
                                  "@kind", box kind
                                  "@identity", box identity
                                  "@revision", box (Revision.toInt64 recordedRevision) ]
                            |> ignore)

                        let updated =
                            Rows.execute
                                connection
                                transaction
                                "UPDATE resource_usage SET retained_record_units = retained_record_units + @recorded_units, open_reserve_units = open_reserve_units + @open_reserve, protected_reserve_units = CASE WHEN protected_reserve_units < @protected_reserve THEN @protected_reserve ELSE protected_reserve_units END WHERE singleton = 1;"
                                [ "@recorded_units", box recordedUnits
                                  "@open_reserve", box openReserve
                                  "@protected_reserve", box protectedRequired ]

                        if updated <> 1 then
                            invalidOp "agent store is missing resource usage"

                        transaction.Commit()

                        Ok(
                            ModelCallRecord(
                                toCall
                                    agent
                                    id
                                    totalCapacity
                                    responseReserve
                                    recoveryReserve
                                    (ModelResourceLimits.maximumAttemptMilliseconds resourceLimits)
                                    context,
                                ModelCallDisposition.Created
                            )
                        )
                    | _ -> error (Some id) (Some eventId) ModelCallFailure.CapacityExhausted
        with
        | ModelCallAbort failure -> Error failure
        | :? InvalidOperationException as failure ->
            error None (Some eventId) (ModelCallFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error None (Some eventId) (ModelCallFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error None (Some eventId) (ModelCallFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure ->
            error None (Some eventId) (ModelCallFailure.StorageFailure failure.Message)

    let openRecorded agent id =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT event_id, context_payload, context_digest, context_byte_length, total_capacity_units, response_reserve_units, recovery_reserve_units, status, context_encoding FROM model_calls WHERE call_id = @call_id;"

            Rows.parameter command "@call_id" (ModelCallId.toText id)
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                error (Some id) None ModelCallFailure.Missing
            else
                let eventId =
                    EventId.tryParse (reader.GetString(0))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored event identity: %A" failure))

                if not (String.Equals(reader.GetString(7), "recorded", StringComparison.Ordinal)) then
                    error (Some id) (Some eventId) ModelCallFailure.NotRecorded
                elif not (String.Equals(reader.GetString(8), Codec.encoding, StringComparison.Ordinal)) then
                    invalidOp "stored model context has an unsupported encoding"
                else
                    let totalCapacity = reader.GetInt64(4)
                    let responseReserve = reader.GetInt64(5)
                    let recoveryReserve = reader.GetInt64(6)
                    let context = loadPayload reader 1 2 3 totalCapacity

                    if AgentEvent.id (ModelContext.event context) <> eventId then
                        invalidOp "stored model context names another event"

                    if reader.Read() then
                        invalidOp "a model call identity has duplicate rows"

                    reader.Close()

                    let maximumAttemptMilliseconds =
                        ResourceLedger.maximumModelTimeInTransaction connection transaction (ModelCallId.toText id)

                    transaction.Commit()

                    Ok(toCall agent id totalCapacity responseReserve recoveryReserve maximumAttemptMilliseconds context)
        with
        | :? InvalidOperationException as failure ->
            error (Some id) None (ModelCallFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error (Some id) None (ModelCallFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error (Some id) None (ModelCallFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure ->
            error (Some id) None (ModelCallFailure.StorageFailure failure.Message)

    let internal tryOpenRecordedForThread agent threadId =
        try
            let callId =
                use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

                use transaction = connection.BeginTransaction(true)
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT call_id FROM model_calls WHERE thread_id = @thread_id AND status = 'recorded';"

                Rows.parameter command "@thread_id" (ThreadId.toText threadId)
                use reader = command.ExecuteReader()

                let result =
                    if reader.Read() then
                        let id =
                            ModelCallId.tryParse (reader.GetString(0))
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "invalid stored model call identity: %A" failure))

                        if reader.Read() then
                            invalidOp "a thread has multiple recorded model calls"

                        Some id
                    else
                        None

                reader.Close()
                transaction.Commit()
                result

            match callId with
            | None -> Ok None
            | Some id -> openRecorded agent id |> Result.map Some
        with
        | :? InvalidOperationException as failure -> error None None (ModelCallFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error None None (ModelCallFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error None None (ModelCallFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error None None (ModelCallFailure.StorageFailure failure.Message)
