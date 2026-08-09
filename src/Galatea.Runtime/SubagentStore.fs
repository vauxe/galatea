namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal SubagentStore =

    exception private SubagentAbort of SubagentError

    let internal error action subagent reason =
        { actionId = action
          subagentId = subagent
          reason = reason }

    let internal abort action subagent reason =
        raise (SubagentAbort(error action subagent reason))

    let internal protect action subagent work =
        try
            work ()
        with
        | SubagentAbort failure -> Error failure
        | :? InvalidOperationException as failure ->
            Error(error action subagent (SubagentFailure.CorruptStore failure.Message))
        | :? SqliteException as failure -> Error(error action subagent (SubagentFailure.StorageFailure failure.Message))
        | :? IOException as failure -> Error(error action subagent (SubagentFailure.StorageFailure failure.Message))
        | :? UnauthorizedAccessException as failure ->
            Error(error action subagent (SubagentFailure.StorageFailure failure.Message))

    let internal withDispatcher dispatcher action subagent work =
        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> Error(error action subagent (SubagentFailure.Dispatcher failure.reason))
        | Ok lease ->
            use _lease = lease
            work (Dispatcher.agent dispatcher)

    let internal ensureCurrent dispatcher action subagent connection transaction =
        if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
            abort action subagent (SubagentFailure.Dispatcher DispatcherFailure.NotActive)

    let internal instantValue (Instant value) = value

    let internal optionalInstant (reader: SqliteDataReader) index =
        if reader.IsDBNull index then
            None
        else
            Some(Instant(reader.GetInt64 index))

    let internal optionalString (reader: SqliteDataReader) index =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetString index)

    let internal statusText =
        function
        | SubagentStatus.Running -> "running"
        | SubagentStatus.CancelRequested -> "cancel_requested"
        | SubagentStatus.Completed -> "completed"
        | SubagentStatus.Failed -> "failed"
        | SubagentStatus.Lost -> "lost"
        | SubagentStatus.Cancelled -> "cancelled"

    let internal parseStatus =
        function
        | "running" -> SubagentStatus.Running
        | "cancel_requested" -> SubagentStatus.CancelRequested
        | "completed" -> SubagentStatus.Completed
        | "failed" -> SubagentStatus.Failed
        | "lost" -> SubagentStatus.Lost
        | "cancelled" -> SubagentStatus.Cancelled
        | _ -> invalidOp "stored subagent status is invalid"

    let internal terminalText =
        function
        | SubagentTerminalKind.Completed -> "completed"
        | SubagentTerminalKind.Failed -> "failed"
        | SubagentTerminalKind.Lost -> "lost"
        | SubagentTerminalKind.Cancelled -> "cancelled"

    let internal parseTerminal =
        function
        | "completed" -> SubagentTerminalKind.Completed
        | "failed" -> SubagentTerminalKind.Failed
        | "lost" -> SubagentTerminalKind.Lost
        | "cancelled" -> SubagentTerminalKind.Cancelled
        | _ -> invalidOp "stored subagent terminal kind is invalid"

    let internal commandKindText =
        function
        | SubagentCommandKind.Steer -> "steer"
        | SubagentCommandKind.Cancel -> "cancel"

    let internal parseCommandKind =
        function
        | "steer" -> SubagentCommandKind.Steer
        | "cancel" -> SubagentCommandKind.Cancel
        | _ -> invalidOp "stored subagent command kind is invalid"

    let internal commandOutcomeText =
        function
        | SubagentCommandOutcome.Accepted -> "accepted"
        | SubagentCommandOutcome.Inactive -> "inactive"

    let internal parseCommandOutcome =
        function
        | "accepted" -> SubagentCommandOutcome.Accepted
        | "inactive" -> SubagentCommandOutcome.Inactive
        | _ -> invalidOp "stored subagent command outcome is invalid"

    let internal nonBlank maximum value =
        match ExactText.tryCreate maximum value with
        | Error failure -> invalidOp (sprintf "stored subagent text is invalid: %A" failure)
        | Ok text ->
            NonBlankText.tryCreate text
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored subagent text is invalid: %A" failure))

    let internal contract name digest =
        let parsedDigest =
            ContentDigest.tryParse digest
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored subagent tool digest is invalid: %A" failure))

        ToolContractKey.create (nonBlank 256L name) parsedDigest

    let internal loadTools (connection: SqliteConnection) (transaction: SqliteTransaction) subagentId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT tool_name, tool_digest FROM subagent_tools WHERE subagent_id = @subagent_id ORDER BY tool_order;"

        Rows.parameter command "@subagent_id" (SubagentId.toText subagentId)
        use reader = command.ExecuteReader()
        let tools = ResizeArray<ToolContractKey>()

        while reader.Read() do
            tools.Add(contract (reader.GetString(0)) (reader.GetString(1)))

        List.ofSeq tools

    let internal loadWith
        limits
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        whereClause
        parameterName
        parameterValue
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT s.subagent_id, s.start_action_id, s.caller_thread_id, s.child_thread_id, t.revision, t.event_position, t.working_directory, t.working_directory_utf8_bytes, s.initial_event_id, s.initial_content_id, s.provider, s.account, s.model, s.transport, s.credential_binding, s.environment_binding, s.depth, s.maximum_turns, s.maximum_actions_per_turn, s.maximum_duration_ms, s.status, s.created_at, s.cancel_requested_at, s.terminal_kind, s.terminal_content_id, s.terminal_at, (SELECT COUNT(*) FROM model_calls mc WHERE mc.thread_id = s.child_thread_id) FROM subagents s JOIN threads t ON t.thread_id = s.child_thread_id WHERE "
            + whereClause
            + ";"

        Rows.parameter command parameterName parameterValue
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let subagentId =
                SubagentId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent identity is invalid: %A" failure))

            let startAction =
                ActionId.tryParse (reader.GetString(1))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent start action is invalid: %A" failure))

            let callerThread =
                ThreadId.tryParse (reader.GetString(2))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent caller thread is invalid: %A" failure))

            let childThreadId =
                ThreadId.tryParse (reader.GetString(3))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent child thread is invalid: %A" failure))

            let revision =
                Revision.tryCreate (reader.GetInt64(4))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent thread revision is invalid: %A" failure))

            let position =
                EventPosition.tryCreate (reader.GetInt64(5))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent thread position is invalid: %A" failure))

            let workingDirectory = nonBlank (reader.GetInt64(7)) (reader.GetString(6))

            let initialEvent =
                EventId.tryParse (reader.GetString(8))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent initial event is invalid: %A" failure))

            let contentLimits = SubagentLimits.content limits

            let initial =
                Rows.loadContent connection transaction contentLimits (reader.GetString(9))
                |> StateContent.tryCreate contentLimits
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent initial content is invalid: %A" failure))

            let model =
                ModelBinding.tryCreate
                    (reader.GetString(10))
                    (reader.GetString(11))
                    (reader.GetString(12))
                    (reader.GetString(13))
                    (reader.GetString(14))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent model binding is invalid: %A" failure))

            let environment = nonBlank 256L (reader.GetString(15))
            let status = parseStatus (reader.GetString(20))
            let cancelRequestedAt = optionalInstant reader 22
            let terminalKind = optionalString reader 23 |> Option.map parseTerminal
            let terminalContentId = optionalString reader 24
            let terminalAt = optionalInstant reader 25
            let depth = reader.GetInt32(16)
            let maximumTurns = reader.GetInt32(17)
            let maximumActionsPerTurn = reader.GetInt32(18)
            let maximumDurationMilliseconds = reader.GetInt64(19)
            let createdAt = Instant(reader.GetInt64(21))
            let turnCount = reader.GetInt32(26)

            if reader.Read() then
                invalidOp "a subagent selector returned duplicate rows"

            reader.Close()

            let terminal =
                match terminalKind, terminalContentId, terminalAt with
                | None, None, None -> None
                | Some kind, Some contentId, Some at ->
                    let content =
                        Rows.loadContent connection transaction contentLimits contentId
                        |> StateContent.tryCreate contentLimits
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "stored subagent terminal content is invalid: %A" failure))

                    Some(kind, content, at)
                | _ -> invalidOp "stored subagent terminal fields are inconsistent"

            Some
                { idValue = subagentId
                  startActionValue = startAction
                  callerThreadValue = callerThread
                  childThreadValue = ThreadContext.create childThreadId revision position workingDirectory
                  initialEventValue = initialEvent
                  initialValue = initial
                  toolsValue = loadTools connection transaction subagentId
                  modelValue = model
                  environmentValue = environment
                  depthValue = depth
                  maximumTurnsValue = maximumTurns
                  maximumActionsPerTurnValue = maximumActionsPerTurn
                  maximumDurationMillisecondsValue = maximumDurationMilliseconds
                  turnCountValue = turnCount
                  statusValue = status
                  createdAtValue = createdAt
                  cancelRequestedAtValue = cancelRequestedAt
                  terminalValue = terminal }

    let internal load limits connection transaction subagentId =
        loadWith
            limits
            connection
            transaction
            "s.subagent_id = @subagent_id"
            "@subagent_id"
            (SubagentId.toText subagentId)

    let internal loadByStartAction limits connection transaction actionId =
        loadWith limits connection transaction "s.start_action_id = @action_id" "@action_id" (ActionId.toText actionId)

    let internal contentUnits content =
        StateContent.content content
        |> List.sumBy (function
            | AgentContent.Text text -> ExactText.utf8ByteLength text
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                ExactContentRef.byteLength reference
                + (reference
                   |> ExactContentRef.preview
                   |> Option.map ExactText.utf8ByteLength
                   |> Option.defaultValue 0L))

    let internal retain limits action subagent connection transaction units =
        let admission = SubagentLimits.admission limits

        let used =
            Rows.scalarInt64
                connection
                transaction
                "SELECT ordinary_admission_units + retained_record_units + open_reserve_units + protected_reserve_units FROM resource_usage WHERE singleton = 1;"
                []

        let available =
            AdmissionLimits.totalCapacityUnits admission
            - AdmissionLimits.recoveryReserveUnits admission

        if units < 0L || units > available || used > available - units then
            abort action subagent SubagentFailure.StorageCapacityExhausted

        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE resource_usage SET retained_record_units = retained_record_units + @units WHERE singleton = 1 AND retained_record_units <= @ceiling;"
                [ "@units", box units; "@ceiling", box (Int64.MaxValue - units) ]

        if updated <> 1 then
            invalidOp "subagent storage accounting could not be applied"

    let internal validateContent limits agent connection transaction content =
        let parts = StateContent.content content

        if List.isEmpty parts then
            abort None None SubagentFailure.InvalidSpecification

        match AgentContent.validate (SubagentLimits.content limits) parts with
        | Error failure -> abort None None (SubagentFailure.InvalidContent failure)
        | Ok() -> ()

        for part in parts do
            match part with
            | AgentContent.Text _ -> ()
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                match
                    Content.validateInTransaction
                        ContentOperation.Validate
                        (SubagentLimits.content limits).maxReferencedBytes
                        (Agent.store agent)
                        connection
                        transaction
                        reference
                with
                | Ok _ -> ()
                | Error failure -> abort None None (SubagentFailure.InvalidContentReference failure.reason)

        let contentId = Canonical.contentId parts
        Rows.insertContent connection transaction (SubagentLimits.content limits) contentId parts
        contentId

    let internal actionContext
        dispatcher
        agent
        action
        subagent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: ActionAttempt)
        =
        let actionId = ActionAttempt.action attempt

        if
            Agent.id (ActionAttempt.agent attempt) <> Agent.id agent
            || DispatchAuthorization.agent (ActionAttempt.authorization attempt)
               <> Agent.id agent
        then
            abort action subagent SubagentFailure.AttemptMismatch

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT a.thread_id, a.status, aa.attempt_kind, aa.dispatcher_generation, aa.dispatcher_owner FROM actions a JOIN action_attempts aa ON aa.action_id = a.action_id WHERE a.action_id = @action_id AND aa.attempt_number = @attempt_number;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        Rows.parameter command "@attempt_number" (ActionAttempt.number attempt)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            abort action subagent SubagentFailure.AttemptMismatch

        let thread =
            ThreadId.tryParse (reader.GetString(0))
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored subagent command thread is invalid: %A" failure))

        let status = reader.GetString(1)
        let attemptKind = reader.GetString(2)
        let generation = reader.GetInt64(3)
        let owner = reader.GetString(4)
        let authorization = ActionAttempt.authorization attempt

        if reader.Read() then
            invalidOp "a subagent action attempt has duplicate rows"

        if
            not (String.Equals(attemptKind, "initial", StringComparison.Ordinal))
            || ActionAttempt.number attempt <> 1L
            || generation <> Dispatcher.generation dispatcher
            || generation <> DispatchAuthorization.dispatcherGeneration authorization
            || not (String.Equals(owner, Dispatcher.owner dispatcher |> DispatcherOwner.text, StringComparison.Ordinal))
            || not (
                String.Equals(
                    owner,
                    DispatchAuthorization.dispatcherOwner authorization |> DispatcherOwner.text,
                    StringComparison.Ordinal
                )
            )
        then
            abort action subagent SubagentFailure.AttemptMismatch

        thread, status

    let internal callerCapabilities (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT mc.context_encoding, mc.context_digest, mc.context_byte_length, mc.context_payload, mc.total_capacity_units FROM actions a JOIN transitions t ON t.event_id = a.event_id JOIN model_calls mc ON mc.call_id = t.call_id WHERE a.action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "a subagent start action has no originating model context"

        let encoding = reader.GetString(0)
        let digest = reader.GetString(1)
        let byteLength = reader.GetInt64(2)
        let totalCapacity = reader.GetInt64(4)

        if
            byteLength < 0L
            || byteLength > totalCapacity
            || byteLength > int64 Array.MaxLength
        then
            invalidOp "a subagent start context exceeds its recorded capacity"

        let payload = reader.GetFieldValue<byte[]>(3)

        if reader.Read() then
            invalidOp "a subagent start action has duplicate model contexts"

        if
            not (String.Equals(encoding, Codec.encoding, StringComparison.Ordinal))
            || payload.LongLength <> byteLength
            || not (String.Equals(Codec.digest payload, digest, StringComparison.Ordinal))
        then
            invalidOp "a subagent start context is not exact"

        let context =
            Codec.decode<ModelContext> payload
            |> Result.defaultWith (fun failure -> invalidOp ("a subagent start context cannot be decoded: " + failure))

        context |> ModelContext.capabilities |> ContextCapabilities.values

    let internal parentDepth (connection: SqliteConnection) (transaction: SqliteTransaction) callerThread =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT depth FROM subagents WHERE child_thread_id = @thread_id;"
        Rows.parameter command "@thread_id" (ThreadId.toText callerThread)
        let value = command.ExecuteScalar()

        if isNull value || Convert.IsDBNull value then
            0
        else
            Convert.ToInt32 value

    let internal validateStart limits connection transaction actionId callerThread specification =
        if
            specification.maximumTurns <= 0
            || specification.maximumTurns > SubagentLimits.maximumTurns limits
            || specification.maximumActionsPerTurn < 0
            || specification.maximumActionsPerTurn > SubagentLimits.maximumActionsPerTurn limits
            || specification.maximumDurationMilliseconds <= 0L
            || specification.maximumDurationMilliseconds > SubagentLimits.maximumDurationMilliseconds limits
            || List.isEmpty (StateContent.content specification.initial)
        then
            abort (Some actionId) None SubagentFailure.InvalidSpecification

        if List.length specification.tools > SubagentLimits.maximumTools limits then
            abort (Some actionId) None SubagentFailure.ToolLimitExceeded

        let distinct = specification.tools |> Set.ofList

        if Set.count distinct <> List.length specification.tools then
            abort (Some actionId) None SubagentFailure.InvalidSpecification

        let caller = callerCapabilities connection transaction actionId

        for tool in specification.tools do
            if not (ActionCapabilities.contains (ActionCapability.Tool tool) caller) then
                abort (Some actionId) None SubagentFailure.ToolNotGranted

        let depth = parentDepth connection transaction callerThread + 1

        if depth > SubagentLimits.maximumDepth limits then
            abort (Some actionId) None SubagentFailure.DepthLimitExceeded

        depth

    let internal sameStart specification callerThread subagent =
        Subagent.callerThread subagent = callerThread
        && Subagent.initial subagent = specification.initial
        && Subagent.tools subagent = specification.tools
        && Subagent.model subagent = specification.model
        && Subagent.environment subagent = specification.environment
        && (subagent |> Subagent.childThread |> ThreadContext.workingDirectory) = specification.workingDirectory
        && Subagent.maximumTurns subagent = specification.maximumTurns
        && Subagent.maximumActionsPerTurn subagent = specification.maximumActionsPerTurn
        && Subagent.maximumDurationMilliseconds subagent = specification.maximumDurationMilliseconds
        && Subagent.createdAt subagent = specification.createdAt

    let internal eventSource subagentId =
        EventSource.tryCreate "galatea-subagent" (SubagentId.toText subagentId) None
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid subagent event source: %A" failure))

    let start limits dispatcher attempt specification =
        let actionId = ActionAttempt.action attempt

        withDispatcher dispatcher (Some actionId) None (fun agent ->
            protect (Some actionId) None (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher (Some actionId) None connection transaction

                let callerThread, actionStatus =
                    actionContext dispatcher agent (Some actionId) None connection transaction attempt

                match loadByStartAction limits connection transaction actionId with
                | Some existing ->
                    if not (sameStart specification callerThread existing) then
                        abort (Some actionId) (Some(Subagent.id existing)) SubagentFailure.CommandConflict

                    transaction.Commit()
                    Ok(SubagentStartResult.create existing SubagentWriteDisposition.Existing)
                | None ->
                    if not (String.Equals(actionStatus, "authorized", StringComparison.Ordinal)) then
                        abort (Some actionId) None SubagentFailure.ActionNotAuthorized

                    let active =
                        Rows.scalarInt64
                            connection
                            transaction
                            "SELECT COUNT(*) FROM subagents WHERE status IN ('running', 'cancel_requested');"
                            []

                    if active >= int64 (SubagentLimits.maximumActive limits) then
                        abort (Some actionId) None SubagentFailure.ActiveLimitExhausted

                    let depth =
                        validateStart limits connection transaction actionId callerThread specification

                    let subagentId = SubagentId.derive (Agent.id agent) actionId

                    let childThreadId =
                        ThreadId.derive
                            [ AgentId.toText (Agent.id agent)
                              "subagent-thread"
                              SubagentId.toText subagentId ]
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "could not derive subagent thread identity: %A" failure))

                    match
                        Thread.createInTransaction
                            (SubagentLimits.threads limits)
                            agent
                            connection
                            transaction
                            childThreadId
                            (specification.workingDirectory |> NonBlankText.text |> ExactText.value)
                    with
                    | Error failure -> abort (Some actionId) (Some subagentId) (SubagentFailure.Thread failure.reason)
                    | Ok _ -> ()

                    let occurrence: EventOccurrence =
                        { upstreamIdentity =
                            UpstreamIdentity.tryCreate "start"
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "invalid subagent start identity: %A" failure))
                          thread = childThreadId
                          source = eventSource subagentId
                          kind = EventKind.Input
                          content = StateContent.content specification.initial
                          admittedAt = specification.createdAt }

                    let initialEvent =
                        match
                            Admission.admitInTransaction
                                (SubagentLimits.admission limits)
                                agent
                                connection
                                transaction
                                occurrence
                        with
                        | Ok result -> result |> AdmissionResult.event |> AgentEvent.id
                        | Error failure ->
                            abort (Some actionId) (Some subagentId) (SubagentFailure.Admission failure.reason)

                    let units =
                        1024L
                        + contentUnits specification.initial
                        + int64 (Utf8.byteCount (SubagentId.toText subagentId))
                        + int64 (Utf8.byteCount (ActionId.toText actionId))
                        + int64 (Utf8.byteCount (ThreadId.toText childThreadId))
                        + int64 (Utf8.byteCount (ModelBinding.provider specification.model))
                        + int64 (Utf8.byteCount (ModelBinding.account specification.model))
                        + int64 (Utf8.byteCount (ModelBinding.model specification.model))
                        + int64 (Utf8.byteCount (ModelBinding.transport specification.model))
                        + int64 (Utf8.byteCount (ModelBinding.credentialBinding specification.model))
                        + int64 (ExactText.utf8ByteLength (NonBlankText.text specification.environment))
                        + (specification.tools
                           |> List.sumBy (fun tool ->
                               int64 (
                                   Utf8.byteCount (
                                       tool |> ToolContractKey.name |> NonBlankText.text |> ExactText.value
                                   )
                               )
                               + int64 (Utf8.byteCount (tool |> ToolContractKey.digest |> ContentDigest.toText))))

                    retain limits (Some actionId) (Some subagentId) connection transaction units

                    let initialContentId =
                        Canonical.contentId (StateContent.content specification.initial)

                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO subagents(subagent_id, start_action_id, caller_thread_id, child_thread_id, initial_event_id, initial_content_id, provider, account, model, transport, credential_binding, environment_binding, depth, maximum_turns, maximum_actions_per_turn, maximum_duration_ms, status, created_at, cancel_requested_at, terminal_kind, terminal_content_id, terminal_at) VALUES (@subagent_id, @start_action_id, @caller_thread_id, @child_thread_id, @initial_event_id, @initial_content_id, @provider, @account, @model, @transport, @credential_binding, @environment_binding, @depth, @maximum_turns, @maximum_actions_per_turn, @maximum_duration_ms, 'running', @created_at, NULL, NULL, NULL, NULL);"
                        [ "@subagent_id", box (SubagentId.toText subagentId)
                          "@start_action_id", box (ActionId.toText actionId)
                          "@caller_thread_id", box (ThreadId.toText callerThread)
                          "@child_thread_id", box (ThreadId.toText childThreadId)
                          "@initial_event_id", box (EventId.toText initialEvent)
                          "@initial_content_id", box initialContentId
                          "@provider", box (ModelBinding.provider specification.model)
                          "@account", box (ModelBinding.account specification.model)
                          "@model", box (ModelBinding.model specification.model)
                          "@transport", box (ModelBinding.transport specification.model)
                          "@credential_binding", box (ModelBinding.credentialBinding specification.model)
                          "@environment_binding",
                          box (specification.environment |> NonBlankText.text |> ExactText.value)
                          "@depth", box depth
                          "@maximum_turns", box specification.maximumTurns
                          "@maximum_actions_per_turn", box specification.maximumActionsPerTurn
                          "@maximum_duration_ms", box specification.maximumDurationMilliseconds
                          "@created_at", box (instantValue specification.createdAt) ]
                    |> ignore

                    specification.tools
                    |> List.iteri (fun order tool ->
                        Rows.execute
                            connection
                            transaction
                            "INSERT INTO subagent_tools(subagent_id, tool_order, tool_name, tool_digest) VALUES (@subagent_id, @tool_order, @tool_name, @tool_digest);"
                            [ "@subagent_id", box (SubagentId.toText subagentId)
                              "@tool_order", box order
                              "@tool_name",
                              box (tool |> ToolContractKey.name |> NonBlankText.text |> ExactText.value)
                              "@tool_digest", box (tool |> ToolContractKey.digest |> ContentDigest.toText) ]
                        |> ignore)

                    let created =
                        load limits connection transaction subagentId
                        |> Option.defaultWith (fun () -> invalidOp "created subagent is missing")

                    transaction.Commit()
                    Ok(SubagentStartResult.create created SubagentWriteDisposition.Created)))

    let internal loadCommand limits (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT subagent_id, command_kind, outcome, content_id, event_id, recorded_at FROM subagent_commands WHERE action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let subagentId =
                SubagentId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored subagent command identity is invalid: %A" failure))

            let kind = parseCommandKind (reader.GetString(1))
            let outcome = parseCommandOutcome (reader.GetString(2))
            let contentId = optionalString reader 3

            let eventId =
                optionalString reader 4
                |> Option.map (fun value ->
                    EventId.tryParse value
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "stored subagent command event is invalid: %A" failure)))

            let recordedAt = Instant(reader.GetInt64(5))

            if reader.Read() then
                invalidOp "a subagent action has duplicate command rows"

            reader.Close()

            let content =
                contentId
                |> Option.map (fun id ->
                    Rows.loadContent connection transaction (SubagentLimits.content limits) id
                    |> StateContent.tryCreate (SubagentLimits.content limits)
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "stored subagent command content is invalid: %A" failure)))

            Some(SubagentCommand.create actionId subagentId kind outcome content eventId recordedAt)

    let internal insertCommand connection transaction actionId subagentId kind outcome contentId eventId recordedAt =
        Rows.execute
            connection
            transaction
            "INSERT INTO subagent_commands(action_id, subagent_id, command_kind, outcome, content_id, event_id, recorded_at) VALUES (@action_id, @subagent_id, @command_kind, @outcome, @content_id, @event_id, @recorded_at);"
            [ "@action_id", box (ActionId.toText actionId)
              "@subagent_id", box (SubagentId.toText subagentId)
              "@command_kind", box (commandKindText kind)
              "@outcome", box (commandOutcomeText outcome)
              "@content_id", contentId |> Option.map box |> Option.defaultValue (box DBNull.Value)
              "@event_id",
              eventId
              |> Option.map (EventId.toText >> box)
              |> Option.defaultValue (box DBNull.Value)
              "@recorded_at", box (instantValue recordedAt) ]
        |> ignore
