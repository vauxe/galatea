namespace Galatea.Runtime

open System
open System.Globalization
open Galatea.Core
open Microsoft.Data.Sqlite

module internal TransitionRecords =

    type private HistoryRecord =
        { position: int64
          id: HistoryId
          source: HistorySource
          kind: HistoryCandidateKind
          detail: HistoryDetail }

    let private checkedAdd left right =
        if left < 0L || right < 0L || left > Int64.MaxValue - right then
            None
        else
            Some(left + right)

    let private actionContent intent =
        match intent with
        | ActionIntent.Reply content
        | ActionIntent.InternalContinuation content -> content
        | ActionIntent.ToolCall request -> ToolRequest.input request

    let private historyId eventId kind (order: int) =
        HistoryId.derive [ EventId.toText eventId; kind; order.ToString(CultureInfo.InvariantCulture) ]
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not derive history identity: %A" failure))

    let private historySourceFields =
        function
        | HistorySource.Event source ->
            let principal, assurance =
                match EventSource.authenticatedPrincipal source with
                | None -> box DBNull.Value, box DBNull.Value
                | Some value ->
                    box (AuthenticatedPrincipal.identity value), box (AuthenticatedPrincipal.assurance value)

            "event",
            box DBNull.Value,
            box (EventSource.adapter source),
            box (EventSource.channel source),
            principal,
            assurance
        | HistorySource.Agent id ->
            "agent", box (AgentId.toText id), box DBNull.Value, box DBNull.Value, box DBNull.Value, box DBNull.Value
        | HistorySource.Action id ->
            "action", box (ActionId.toText id), box DBNull.Value, box DBNull.Value, box DBNull.Value, box DBNull.Value

    let private historyKindFields =
        function
        | HistoryCandidateKind.Event kind -> "event", box (Canonical.eventKindText kind)
        | HistoryCandidateKind.Reply -> "reply", box DBNull.Value
        | HistoryCandidateKind.StateChange -> "state_change", box DBNull.Value
        | HistoryCandidateKind.ActionIntent -> "action_intent", box DBNull.Value
        | HistoryCandidateKind.ActionResult -> "action_result", box DBNull.Value
        | HistoryCandidateKind.Failure -> "failure", box DBNull.Value

    let private historyDetailFields connection transaction limits =
        function
        | HistoryDetail.Empty -> "empty", box DBNull.Value, box DBNull.Value, box DBNull.Value
        | HistoryDetail.Available content ->
            let parts = StateContent.content content
            let contentId = Canonical.contentId parts
            Rows.insertContent connection transaction (StateLimits.content limits) contentId parts
            "available", box contentId, box DBNull.Value, box DBNull.Value
        | HistoryDetail.Unavailable reason ->
            let text = NonBlankText.text reason

            "unavailable", box DBNull.Value, box (ExactText.value text), box (ExactText.utf8ByteLength text)

    let private insertHistory
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        limits
        threadId
        recordedAt
        record
        =
        let sourceKind, sourceIdentity, adapter, channel, principal, assurance =
            historySourceFields record.source

        let kind, eventKind = historyKindFields record.kind

        let detailKind, contentId, unavailable, unavailableBytes =
            historyDetailFields connection transaction limits record.detail

        let (Instant recordedAtValue) = recordedAt

        Rows.execute
            connection
            transaction
            "INSERT INTO history(history_position, history_id, thread_id, revision, recorded_at, source_kind, source_identity, source_adapter, source_channel, source_principal, source_assurance, kind, event_kind, detail_kind, content_id, unavailable_reason, unavailable_reason_utf8_bytes) VALUES (@position, @history_id, @thread_id, 0, @recorded_at, @source_kind, @source_identity, @source_adapter, @source_channel, @source_principal, @source_assurance, @kind, @event_kind, @detail_kind, @content_id, @unavailable, @unavailable_bytes);"
            [ "@position", box record.position
              "@history_id", box (HistoryId.toText record.id)
              "@thread_id", box (ThreadId.toText threadId)
              "@recorded_at", box recordedAtValue
              "@source_kind", box sourceKind
              "@source_identity", sourceIdentity
              "@source_adapter", adapter
              "@source_channel", channel
              "@source_principal", principal
              "@source_assurance", assurance
              "@kind", box kind
              "@event_kind", eventKind
              "@detail_kind", box detailKind
              "@content_id", contentId
              "@unavailable", unavailable
              "@unavailable_bytes", unavailableBytes ]
        |> ignore

    let private eventHistoryDetail limits content =
        match StateContent.tryCreate (StateLimits.content limits) content with
        | Ok value -> HistoryDetail.Available value
        | Error StateContentError.Empty -> HistoryDetail.Empty
        | Error failure -> invalidOp (sprintf "invalid accepted event history: %A" failure)

    let private appliedContent priorViews =
        function
        | AppliedChange.ProfileReplaced profile -> Some(Profile.content profile)
        | AppliedChange.GoalCreated goal
        | AppliedChange.GoalRevised goal
        | AppliedChange.GoalStatusChanged goal -> Some(Goal.content goal)
        | AppliedChange.MemoryCreated memory
        | AppliedChange.MemoryRevised memory
        | AppliedChange.MemoryPinChanged memory -> Some(memory |> Memory.body |> MemoryBody.content)
        | AppliedChange.MemoryRetired(id, _) ->
            CurrentViews.findMemory id priorViews
            |> Option.map (Memory.body >> MemoryBody.content)
        | AppliedChange.HistoryDetailRetired _ -> None

    let private unavailableStateChangeReason =
        ExactText.tryCreate 128L "state-change detail is retained in the transition proposal"
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid state-change detail: %A" failure))
        |> NonBlankText.tryCreate
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid state-change detail: %A" failure))

    let private unavailableStateChangeDetail =
        HistoryDetail.Unavailable unavailableStateChangeReason

    let private stateChangeMetadata =
        function
        | AppliedChange.ProfileReplaced profile ->
            "profile_replaced", box DBNull.Value, box (Revision.toInt64 (Profile.revision profile))
        | AppliedChange.GoalCreated goal ->
            "goal_created", box (GoalId.toText (Goal.id goal)), box (Revision.toInt64 (Goal.revision goal))
        | AppliedChange.GoalRevised goal ->
            "goal_revised", box (GoalId.toText (Goal.id goal)), box (Revision.toInt64 (Goal.revision goal))
        | AppliedChange.GoalStatusChanged goal ->
            "goal_status_changed", box (GoalId.toText (Goal.id goal)), box (Revision.toInt64 (Goal.revision goal))
        | AppliedChange.MemoryCreated memory ->
            "memory_created",
            box (MemoryItemId.toText (Memory.id memory)),
            box (Revision.toInt64 (Memory.revision memory))
        | AppliedChange.MemoryRevised memory ->
            "memory_revised",
            box (MemoryItemId.toText (Memory.id memory)),
            box (Revision.toInt64 (Memory.revision memory))
        | AppliedChange.MemoryPinChanged memory ->
            "memory_pin_changed",
            box (MemoryItemId.toText (Memory.id memory)),
            box (Revision.toInt64 (Memory.revision memory))
        | AppliedChange.MemoryRetired(id, revision) ->
            "memory_retired", box (MemoryItemId.toText id), box (Revision.toInt64 revision)
        | AppliedChange.HistoryDetailRetired _ -> "history_detail_retired", box DBNull.Value, box DBNull.Value

    let private retireHistoryDetails (connection: SqliteConnection) (transaction: SqliteTransaction) changes =
        let reason = NonBlankText.text unavailableStateChangeReason |> ExactText.value

        let reasonBytes =
            NonBlankText.text unavailableStateChangeReason |> ExactText.utf8ByteLength

        for change in changes do
            match AppliedStateChange.change change with
            | AppliedChange.HistoryDetailRetired details ->
                for detail in details do
                    let resulting = detail |> RetiredHistoryDetail.revision |> Revision.toInt64

                    let updated =
                        Rows.execute
                            connection
                            transaction
                            "UPDATE history SET revision = @revision, detail_kind = 'unavailable', content_id = NULL, unavailable_reason = @reason, unavailable_reason_utf8_bytes = @reason_bytes WHERE history_id = @history_id AND revision = @expected_revision;"
                            [ "@revision", box resulting
                              "@reason", box reason
                              "@reason_bytes", box reasonBytes
                              "@history_id", box (detail |> RetiredHistoryDetail.id |> HistoryId.toText)
                              "@expected_revision", box (resulting - 1L) ]

                    if updated <> 1 then
                        invalidOp "history retirement no longer matches its validated revision"
            | _ -> ()

    let private insertStateChanges
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        limits
        eventId
        priorViews
        firstPosition
        changes
        =
        changes
        |> List.iteri (fun order change ->
            let applied = AppliedStateChange.change change
            let kind, target, resultingRevision = stateChangeMetadata applied
            let content = appliedContent priorViews applied

            let contentId =
                content
                |> Option.map (fun value ->
                    let parts = StateContent.content value
                    let id = Canonical.contentId parts
                    Rows.insertContent connection transaction (StateLimits.content limits) id parts
                    box id)
                |> Option.defaultValue (box DBNull.Value)

            Rows.execute
                connection
                transaction
                "INSERT INTO state_changes(event_id, change_order, name, kind, target_identity, resulting_revision, content_id, history_position) VALUES (@event_id, @order, @name, @kind, @target, @revision, @content_id, @history_position);"
                [ "@event_id", box (EventId.toText eventId)
                  "@order", box order
                  "@name", box (AppliedStateChange.name change |> ProposalItemName.value)
                  "@kind", box kind
                  "@target", target
                  "@revision", resultingRevision
                  "@content_id", contentId
                  "@history_position", box (firstPosition + int64 order) ]
            |> ignore)

    let private actionKind =
        function
        | ActionIntent.Reply _ -> "reply"
        | ActionIntent.InternalContinuation _ -> "internal_continuation"
        | ActionIntent.ToolCall _ -> "tool_call"

    let private replyDestination (connection: SqliteConnection) (transaction: SqliteTransaction) eventId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT reply_adapter, reply_channel, reply_principal, reply_assurance FROM events WHERE event_id = @event_id;"

        Rows.parameter command "@event_id" (EventId.toText eventId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "transition event has no reply destination"

        let principal =
            if reader.IsDBNull(2) then
                None
            else
                AuthenticatedPrincipal.tryCreate (reader.GetString(2)) (reader.GetString(3))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored event reply principal is invalid: %A" failure))
                |> Some

        let destination =
            EventSource.tryCreate (reader.GetString(0)) (reader.GetString(1)) principal
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored event reply destination is invalid: %A" failure))

        if reader.Read() then
            invalidOp "transition event has duplicate reply destinations"

        destination

    let private insertActions
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        limits
        eventId
        workingDirectory
        replyDestination
        firstPosition
        actions
        =
        for action in actions do
            let intent = ValidatedAction.intent action
            let content = actionContent intent
            let parts = StateContent.content content
            let contentId = Canonical.contentId parts
            Rows.insertContent connection transaction (StateLimits.content limits) contentId parts

            let toolName, toolDigest, destinationAdapter, destinationChannel, destinationPrincipal, destinationAssurance =
                match intent with
                | ActionIntent.ToolCall request ->
                    let contract = ToolRequest.contract request

                    box (contract |> ToolContractKey.name |> NonBlankText.text |> ExactText.value),
                    box (contract |> ToolContractKey.digest |> ContentDigest.toText),
                    box DBNull.Value,
                    box DBNull.Value,
                    box DBNull.Value,
                    box DBNull.Value
                | ActionIntent.Reply _ ->
                    let principal, assurance =
                        match EventSource.authenticatedPrincipal replyDestination with
                        | None -> box DBNull.Value, box DBNull.Value
                        | Some authenticated ->
                            box (AuthenticatedPrincipal.identity authenticated),
                            box (AuthenticatedPrincipal.assurance authenticated)

                    box DBNull.Value,
                    box DBNull.Value,
                    box (EventSource.adapter replyDestination),
                    box (EventSource.channel replyDestination),
                    principal,
                    assurance
                | ActionIntent.InternalContinuation _ ->
                    box DBNull.Value,
                    box DBNull.Value,
                    box DBNull.Value,
                    box DBNull.Value,
                    box DBNull.Value,
                    box DBNull.Value

            Rows.execute
                connection
                transaction
                "INSERT INTO actions(action_id, event_id, thread_id, working_directory, working_directory_utf8_bytes, action_order, intent_kind, content_id, tool_name, tool_digest, destination_adapter, destination_channel, destination_principal, destination_assurance, status, open_reserve_units, recovery_reserve_units, history_position) VALUES (@action_id, @event_id, @thread_id, @working_directory, @working_directory_utf8_bytes, @order, @kind, @content_id, @tool_name, @tool_digest, @destination_adapter, @destination_channel, @destination_principal, @destination_assurance, 'recorded', 0, 0, @history_position);"
                [ "@action_id", box (ValidatedAction.id action |> ActionId.toText)
                  "@event_id", box (EventId.toText eventId)
                  "@thread_id", box (ValidatedAction.thread action |> ThreadId.toText)
                  "@working_directory", box (workingDirectory |> NonBlankText.text |> ExactText.value)
                  "@working_directory_utf8_bytes",
                  box (workingDirectory |> NonBlankText.text |> ExactText.utf8ByteLength)
                  "@order", box (ValidatedAction.order action)
                  "@kind", box (actionKind intent)
                  "@content_id", box contentId
                  "@tool_name", toolName
                  "@tool_digest", toolDigest
                  "@destination_adapter", destinationAdapter
                  "@destination_channel", destinationChannel
                  "@destination_principal", destinationPrincipal
                  "@destination_assurance", destinationAssurance
                  "@history_position", box (firstPosition + int64 (ValidatedAction.order action)) ]
            |> ignore

    let persist
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        limits
        agent
        callId
        (responseReserveUnits: int64)
        (recoveryReserveUnits: int64)
        pending
        nextThreadValue
        committedAt
        proposalPayload
        (transitionUnits: int64)
        (protectedReserve: int64)
        transition
        =
        let event = PendingState.event pending
        let eventId = AgentEvent.id event
        let threadId = AgentEvent.thread event
        let priorViews = PendingState.views pending
        let changes = ValidatedTransition.changes transition
        let actions = ValidatedTransition.actions transition

        let firstPosition =
            Rows.scalarInt64 connection transaction "SELECT COALESCE(MAX(history_position), 0) + 1 FROM history;" []

        let historyCount = 1L + int64 (List.length changes) + int64 (List.length actions)

        if firstPosition < 1L || firstPosition > Int64.MaxValue - historyCount + 1L then
            invalidOp "history position is exhausted"

        { position = firstPosition
          id = historyId eventId "event" 0
          source = HistorySource.Event(AgentEvent.source event)
          kind = HistoryCandidateKind.Event(AgentEvent.kind event)
          detail = eventHistoryDetail limits (AgentEvent.content event) }
        |> insertHistory connection transaction limits threadId committedAt

        changes
        |> List.iteri (fun order change ->
            let applied = AppliedStateChange.change change

            let detail =
                appliedContent priorViews applied
                |> Option.map HistoryDetail.Available
                |> Option.defaultValue unavailableStateChangeDetail

            { position = firstPosition + 1L + int64 order
              id = historyId eventId "state-change" order
              source = HistorySource.Agent(Agent.id agent)
              kind = HistoryCandidateKind.StateChange
              detail = detail }
            |> insertHistory connection transaction limits threadId committedAt)

        let firstActionPosition = firstPosition + 1L + int64 (List.length changes)

        actions
        |> List.iter (fun action ->
            let intent = ValidatedAction.intent action

            { position = firstActionPosition + int64 (ValidatedAction.order action)
              id = historyId eventId "action-intent" (ValidatedAction.order action)
              source = HistorySource.Agent(Agent.id agent)
              kind =
                match intent with
                | ActionIntent.Reply _ -> HistoryCandidateKind.Reply
                | ActionIntent.InternalContinuation _
                | ActionIntent.ToolCall _ -> HistoryCandidateKind.ActionIntent
              detail = HistoryDetail.Available(actionContent intent) }
            |> insertHistory connection transaction limits threadId committedAt)

        let lastPosition = firstPosition + historyCount - 1L
        let proposalDigest = Codec.digest proposalPayload
        let (Instant committedAtValue) = committedAt

        Rows.execute
            connection
            transaction
            "INSERT INTO transitions(event_id, call_id, committed_at, proposal_encoding, proposal_digest, proposal_byte_length, proposal_payload, first_history_position, last_history_position, transition_units) VALUES (@event_id, @call_id, @committed_at, @encoding, @digest, @byte_length, @payload, @first_history_position, @last_history_position, @transition_units);"
            [ "@event_id", box (EventId.toText eventId)
              "@call_id", box (ModelCallId.toText callId)
              "@committed_at", box committedAtValue
              "@encoding", box Codec.encoding
              "@digest", box proposalDigest
              "@byte_length", box proposalPayload.LongLength
              "@payload", box proposalPayload
              "@first_history_position", box firstPosition
              "@last_history_position", box lastPosition
              "@transition_units", box transitionUnits ]
        |> ignore

        insertStateChanges connection transaction limits eventId priorViews (firstPosition + 1L) changes

        insertActions
            connection
            transaction
            limits
            eventId
            (ThreadContext.workingDirectory nextThreadValue)
            (replyDestination connection transaction eventId)
            firstActionPosition
            actions

        retireHistoryDetails connection transaction changes
        State.replaceViews limits connection transaction (ValidatedTransition.nextViews transition)

        let priorThread = PendingState.thread pending

        let threadUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE threads SET revision = @next_revision, event_position = @next_position, history_count = history_count + @history_count WHERE thread_id = @thread_id AND revision = @current_revision AND event_position = @current_position AND history_count <= @history_count_ceiling;"
                [ "@next_revision", box (nextThreadValue |> ThreadContext.revision |> Revision.toInt64)
                  "@next_position", box (nextThreadValue |> ThreadContext.position |> EventPosition.toInt64)
                  "@history_count", box historyCount
                  "@history_count_ceiling", box (Int64.MaxValue - historyCount)
                  "@thread_id", box (ThreadId.toText threadId)
                  "@current_revision", box (priorThread |> ThreadContext.revision |> Revision.toInt64)
                  "@current_position", box (priorThread |> ThreadContext.position |> EventPosition.toInt64) ]

        if threadUpdated <> 1 then
            invalidOp "validated thread position changed during commit"

        let eventUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE events SET status = 'accepted', accepted_event_position = @event_position, accepted_history_position = @history_position WHERE event_id = @event_id AND status = 'pending';"
                [ "@event_position", box (nextThreadValue |> ThreadContext.position |> EventPosition.toInt64)
                  "@history_position", box firstPosition
                  "@event_id", box (EventId.toText eventId) ]

        if eventUpdated <> 1 then
            invalidOp "validated event changed during commit"

        let callUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE model_calls SET status = 'accepted', closed_at = @closed_at WHERE call_id = @call_id AND status = 'recorded';"
                [ "@closed_at", box committedAtValue
                  "@call_id", box (ModelCallId.toText callId) ]

        if callUpdated <> 1 then
            invalidOp "recorded model call changed during commit"

        let eventCapacity =
            Rows.scalarInt64
                connection
                transaction
                "SELECT capacity_units FROM events WHERE event_id = @event_id;"
                [ "@event_id", box (EventId.toText eventId) ]

        let openReserve = responseReserveUnits + recoveryReserveUnits

        let retainedIncrease =
            checkedAdd eventCapacity transitionUnits
            |> Option.defaultWith (fun () -> invalidOp "retained transition accounting overflowed")

        let usageUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE resource_usage SET ordinary_admission_units = ordinary_admission_units - @event_units, retained_record_units = retained_record_units + @retained_units, open_reserve_units = open_reserve_units - @open_reserve, protected_reserve_units = @protected_reserve WHERE singleton = 1 AND ordinary_admission_units >= @event_units AND open_reserve_units >= @open_reserve;"
                [ "@event_units", box eventCapacity
                  "@retained_units", box retainedIncrease
                  "@open_reserve", box openReserve
                  "@protected_reserve", box protectedReserve ]

        if usageUpdated <> 1 then
            invalidOp "accepted transition accounting could not be applied"

        transition
