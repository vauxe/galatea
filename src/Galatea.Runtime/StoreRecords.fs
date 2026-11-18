namespace Galatea.Runtime

open System
open Microsoft.Data.Sqlite
open Galatea.Core

[<RequireQualifiedAccess>]
type internal ToolReadiness =
    | Ready
    | Running
    | Blocked of string
    | Settled

/// Why a Call stopped. Interruption fences an invocation but preserves its child task's authority.
[<RequireQualifiedAccess>]
type internal CallCancellation =
    | Active
    | AuthorityRevoked
    | Interrupted

/// Codes stored in the `calls.cancelled` column. SQL predicates compare these codes.
module internal CallCancellation =
    let key =
        function
        | CallCancellation.Active -> 0L
        | CallCancellation.AuthorityRevoked -> 1L
        | CallCancellation.Interrupted -> 2L

    let ofKey =
        function
        | 0L -> Ok CallCancellation.Active
        | 1L -> Ok CallCancellation.AuthorityRevoked
        | 2L -> Ok CallCancellation.Interrupted
        | key -> Error(sprintf "Unknown Call cancellation code %d." key)

module internal Database =
    let command (connection: SqliteConnection) (transaction: SqliteTransaction | null) sql parameters =
        let command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command

    let execute connection transaction sql parameters =
        use command = command connection transaction sql parameters
        command.ExecuteNonQuery()

    let scalar connection transaction sql parameters =
        use command = command connection transaction sql parameters
        command.ExecuteScalar()

    let query connection transaction sql parameters read =
        use command = command connection transaction sql parameters
        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield read reader ]

    let blob value = Serialization.encode value |> box

    /// JSON text for `json(@parameter)` when SQL updates one member of a metadata column.
    let json value =
        Serialization.encode value |> Utf8.decode |> box

    let optionalText value =
        value |> Option.map box |> Option.defaultValue (box DBNull.Value)

type internal StoreTransaction =
    { connection: SqliteConnection
      transaction: SqliteTransaction
      limits: ExecutionLimits
      providerCalls: Set<CallId>
      stopping: bool }

module internal StoreRecords =
    let requireAdmission transaction =
        if transaction.stopping then
            Dispatch.reject "The host is stopping. New work is refused."

    let execute (transaction: StoreTransaction) sql parameters =
        Database.execute transaction.connection transaction.transaction sql parameters

    let scalar (transaction: StoreTransaction) sql parameters =
        Database.scalar transaction.connection transaction.transaction sql parameters

    let query (transaction: StoreTransaction) sql parameters read =
        Database.query transaction.connection transaction.transaction sql parameters read

    let nextPosition transaction =
        scalar
            transaction
            "UPDATE metadata SET next_position = next_position + 1 WHERE id = 1 RETURNING next_position - 1;"
            []
        |> unbox<int64>

    let sessionIn transaction id =
        query
            transaction
            "SELECT payload FROM sessions WHERE id = @id;"
            [ "@id", box (SessionId.toText id) ]
            (fun reader -> Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    let unfinishedRootsIn transaction =
        query transaction $"""
            SELECT DISTINCT s.root_id FROM sessions s WHERE (s.execution_call IS NOT NULL AND s.report_input IS NULL) OR (s.ended = 0 AND (
                EXISTS(SELECT 1 FROM calls c WHERE c.session_id = s.id AND c.state <> 'settled')
                OR EXISTS(SELECT 1 FROM entries i WHERE i.session_id = s.id AND i.consumed_by IS NULL AND i.retired = 0 AND i.useful = 1)
                OR json_extract(s.controls, '%s{StorePath.Controls.compactRequested}') = 1
                OR EXISTS(SELECT 1 FROM goals g WHERE g.session_id = s.id AND g.state IN ('active', 'waiting'))
            ));
            """ [] (fun reader ->
            SessionId.tryParse (reader.GetString 0)
            |> Result.mapError _.Message
            |> Stored.corruptOnError)

    let controlsIn transaction id =
        query
            transaction
            "SELECT controls FROM sessions WHERE id = @id;"
            [ "@id", box (SessionId.toText id) ]
            (fun reader -> Serialization.decode<ControlState> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead
        |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

    let rec effectiveSessionIn transaction id =
        sessionIn transaction id
        |> Option.map (fun session ->
            match session.assignment with
            | None -> session
            | Some assignment ->
                let parent = effectiveSessionIn transaction assignment.parent |> Option.get

                { session with
                    binding = ChildBinding.inheritTools parent.binding session.binding })

    let saveControls transaction id controls =
        execute
            transaction
            "UPDATE sessions SET controls = @controls, ended = @ended WHERE id = @id;"
            [ "@id", box (SessionId.toText id)
              "@controls", Database.blob controls
              "@ended", box (if ControlState.ended controls then 1 else 0) ]
        |> ignore

    let rootSessionIn transaction id =
        scalar transaction "SELECT root_id FROM sessions WHERE id = @id;" [ "@id", box (SessionId.toText id) ]
        |> unbox<string>
        |> SessionId.tryParse
        |> Result.mapError _.Message
        |> Stored.corruptOnError

    let budgetUsageIn (transaction: StoreTransaction) session =
        let root = rootSessionIn transaction session

        use command =
            Database.command
                transaction.connection
                transaction.transaction
                "SELECT a.charge FROM observations a JOIN calls c ON c.id = a.id JOIN sessions s ON s.id = c.session_id WHERE s.root_id = @session AND a.charge > 0;"
                [ "@session", box (SessionId.toText root) ]

        use reader = command.ExecuteReader()
        let mutable charged = 0L

        while charged < Int64.MaxValue && reader.Read() do
            charged <- Context.addTokens charged (reader.GetInt64 0)

        charged

    let rec dispatchControlsIn transaction id =
        let own = controlsIn transaction id

        match sessionIn transaction id |> Option.bind _.assignment with
        | None -> own
        | Some assignment ->
            let parent = dispatchControlsIn transaction assignment.parent

            let admitted, cancelled =
                query
                    transaction
                    "SELECT c.position, c.cancelled FROM calls c JOIN sessions s ON s.execution_call = c.id WHERE s.id = @id;"
                    [ "@id", box (SessionId.toText id) ]
                    (fun reader ->
                        reader.GetInt64 0,
                        (CallCancellation.ofKey (reader.GetInt64 1) |> Stored.corruptOnError) =
                            CallCancellation.AuthorityRevoked)
                |> List.exactlyOne

            let stop =
                match own.stop, parent.stop with
                | StopState.Ended, _
                | _, StopState.Ended -> StopState.Ended
                | _ when cancelled || ControlState.cancels admitted parent -> StopState.Revoked
                | StopState.Clear, StopState.Clear -> StopState.Clear
                | _ -> StopState.Stopped

            { own with
                stop = stop
                paused = own.paused || parent.paused
                budgetPaused = own.budgetPaused || parent.budgetPaused
                budget = parent.budget
                cancelledThrough = max own.cancelledThrough parent.cancelledThrough }

    let callIn transaction id =
        query
            transaction
            "SELECT payload, state FROM calls WHERE id = @id;"
            [ "@id", box (CallId.toText id) ]
            (fun reader ->
                if reader.IsDBNull 0 then
                    Dispatch.reject "Call detail is unavailable after retention."

                Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                (CallState.ofKey (reader.GetString 1) |> Stored.corruptOnError))
        |> List.tryHead
        |> Option.defaultWith (fun () -> Dispatch.reject "Call not found.")

    let private outsideCancellationBoundary transaction (call: Call) =
        let controls = dispatchControlsIn transaction call.session
        ControlState.cancels call.position controls

    let private cancellationIn transaction (call: Call) =
        scalar transaction "SELECT cancelled FROM calls WHERE id = @id;" [ "@id", box (CallId.toText call.id) ]
        |> unbox<int64>
        |> CallCancellation.ofKey
        |> Stored.corruptOnError

    let callAuthorityCancelled transaction call =
        outsideCancellationBoundary transaction call
        || cancellationIn transaction call = CallCancellation.AuthorityRevoked

    let callCancelled transaction call =
        transaction.stopping
        || outsideCancellationBoundary transaction call
        || cancellationIn transaction call <> CallCancellation.Active

    let requireDelegationCall transaction id =
        let call, state = callIn transaction id

        if state <> CallState.Running || callCancelled transaction call then
            Dispatch.reject "This delegation Call can no longer change work."

        let current = effectiveSessionIn transaction call.session |> Option.get

        match call.target with
        | CallTarget.Tool(tool, _) when
            [ call.binding; current.binding ]
            |> List.forall (fun binding ->
                Set.contains tool.name binding.tools && Set.contains "delegate" binding.tools)
            ->
            call
        | _ -> Dispatch.reject "Delegation requires an admitted tool Call with delegation authority."

    let observationIn transaction id =
        query
            transaction
            "SELECT payload FROM observations WHERE id = @id;"
            [ "@id", box (CallId.toText id) ]
            (fun reader ->
                if reader.IsDBNull 0 then
                    Dispatch.reject "Invocation outcome detail is unavailable after retention."

                Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead
        |> Option.defaultWith (fun () -> Dispatch.reject "Invocation outcome not found.")

    let outcomeName outcome =
        match outcome with
        | CallOutcome.Returned _ -> "returned"
        | CallOutcome.Refused _ -> "refused"
        | CallOutcome.Failed _ -> "failed"
        | CallOutcome.Indeterminate _ -> "indeterminate"

    /// Digest and byte length of the exact stored record that its metadata describes.
    let private sealedRecord transaction session value =
        if (sessionIn transaction session).IsNone then
            Dispatch.reject "Session not found."

        let bytes = Serialization.encode value
        ContentDigest.compute bytes |> ContentDigest.toText, bytes.LongLength

    let entryMetadata transaction session value name source parent covered : EntryMetadata =
        let digest, byteLength = sealedRecord transaction session value

        { digest = digest
          byteLength = byteLength
          source = source |> Option.map InputSource.key
          parent = parent
          name = name
          coveredThrough = covered
          history_count = None }

    let inputMetadata transaction (input: Input) =
        let parent =
            match input.source with
            | InputSource.Call id -> Some id
            | _ -> None

        let covered =
            match input.kind with
            | InputKind.Summary position -> Some position
            | _ -> None

        entryMetadata transaction input.session input (InputKind.key input.kind) (Some input.source) parent covered

    let callMetadata transaction (call: Call) : CallMetadata =
        let name =
            match call.target with
            | CallTarget.Model -> "model"
            | CallTarget.Tool(tool, _) -> tool.name

        let digest, byteLength = sealedRecord transaction call.session call

        { digest = digest
          byteLength = byteLength
          parent = call.parent
          name = name
          purpose = None
          approval = None
          approval_host = None
          answer_entry = None
          review_revision = None
          review_call = None
          execution_call = None
          tool_authority = None
          authorization_source = None
          host_workspace = None
          host_launch = None }

    let private observationMetadataIn transaction id =
        query
            transaction
            "SELECT metadata FROM observations WHERE id = @id;"
            [ "@id", box (CallId.toText id) ]
            (fun reader -> Serialization.decode<ObservationMetadata> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    let observationMetadata transaction (observation: CallObservation) : ObservationMetadata =
        let call, _ = callIn transaction observation.id
        let digest, byteLength = sealedRecord transaction call.session observation

        // Preserve the bounded estimate captured at dispatch across usage and completion updates.
        let prior =
            observationMetadataIn transaction observation.id
            |> Option.bind _.request_diagnostics

        { digest = digest
          byteLength = byteLength
          parent = call.id
          name = "execution"
          outcome = observation.outcome |> Option.map outcomeName
          usage = observation.usage
          startedAt = observation.startedAt
          completedAt = observation.completedAt
          request_diagnostics = prior
          compaction_result = None }

    let rememberContent transaction kind identity contents =
        execute
            transaction
            "DELETE FROM record_content WHERE record_kind = @kind AND record_id = @id;"
            [ "@kind", box kind; "@id", box identity ]
        |> ignore

        for reference in contents |> List.collect AgentContent.references |> List.distinct do
            execute
                transaction
                "INSERT OR IGNORE INTO record_content(record_kind, record_id, digest) VALUES (@kind, @id, @digest);"
                [ "@kind", box kind
                  "@id", box identity
                  "@digest", box (ExactContentRef.digest reference |> ContentDigest.toText) ]
            |> ignore

    let recordObservationEvidence transaction (observation: CallObservation) =
        let request = observation.request |> Option.toList |> List.map _.prefix

        let outcome =
            match observation.outcome with
            | Some(CallOutcome.Returned(InvocationOutput.Model response)) ->
                response.items
                |> List.choose (function
                    | ModelItem.Text body -> Some body
                    | _ -> None)
            | Some(CallOutcome.Returned(InvocationOutput.Tool body)) -> Option.toList body
            | Some(CallOutcome.Refused problem)
            | Some(CallOutcome.Failed problem)
            | Some(CallOutcome.Indeterminate problem) -> [ problem.detail ]
            | None -> []

        rememberContent transaction "observation" (CallId.toText observation.id) (request @ outcome)

    let appendInput transaction (input: Input) meaning =
        rememberContent transaction "input" (EntryId.toText input.id) [ input.content ]

        execute
            transaction
            "INSERT INTO entries(id, session_id, position, kind, meaning_digest, metadata, payload, useful) VALUES (@id, @session, @position, @kind, @meaning, @metadata, @payload, @useful);"
            [ "@id", box (EntryId.toText input.id)
              "@session", box (SessionId.toText input.session)
              "@position", box input.position
              "@kind", box (InputKind.key input.kind)
              "@meaning", box meaning
              "@useful",
              box (
                  match input.kind with
                  | InputKind.Presentation
                  | InputKind.ContextOnly _
                  | InputKind.Notice -> 0
                  | _ -> 1
              )
              "@metadata", Database.blob (inputMetadata transaction input)
              "@payload", Database.blob input ]
        |> ignore

    let appendControl transaction (record: ControlRecord) meaning =
        let metadata =
            entryMetadata
                transaction
                record.session
                record
                (SessionControl.key record.operation)
                (Some record.source)
                None
                None

        execute
            transaction
            "INSERT INTO entries(id, session_id, position, kind, meaning_digest, metadata, payload, useful, retired) VALUES (@id, @session, @position, 'control', @meaning, @metadata, @payload, 0, 1);"
            [ "@id", box (EntryId.toText record.id)
              "@session", box (SessionId.toText record.session)
              "@position", box record.position
              "@meaning", box meaning
              "@metadata", Database.blob metadata
              "@payload", Database.blob record ]
        |> ignore

    let private recordCall transaction (call: Call) =
        let kind = CallKind.ofTarget call.target

        let revision =
            match call.parent with
            | Some parent ->
                scalar
                    transaction
                    "SELECT goal_revision FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText parent) ]
            | None ->
                scalar
                    transaction
                    "SELECT revision FROM goals WHERE session_id = @session AND state IN ('active', 'waiting');"
                    [ "@session", box (SessionId.toText call.session) ]

        execute
            transaction
            "INSERT INTO calls(id, session_id, position, parent_id, goal_revision, exclusion_key, consumes_slot, kind, state, initial_result, metadata, payload) VALUES (@id, @session, @position, @parent, @revision, @key, @slot, @kind, @state, @initial, @metadata, @payload);"
            [ "@id", box (CallId.toText call.id)
              "@session", box (SessionId.toText call.session)
              "@position", box call.position
              "@parent", call.parent |> Option.map CallId.toText |> Database.optionalText
              "@revision", if isNull revision then box DBNull.Value else revision
              "@key", Database.optionalText call.resources.exclusionKey
              "@slot", box (if call.resources.consumesSlot then 1 else 0)
              "@kind", box (CallKind.key kind)
              "@state",
              box (
                  CallState.key (
                      match kind with
                      | CallKind.Model -> CallState.Running
                      | CallKind.Tool -> CallState.Admitted
                  )
              )
              "@initial",
              box (
                  match call.target with
                  | CallTarget.Tool(_, None) -> 1
                  | _ -> 0
              )
              "@metadata", Database.blob (callMetadata transaction call)
              "@payload", Database.blob call ]
        |> ignore

    let callMetadataIn transaction id =
        query transaction "SELECT metadata FROM calls WHERE id = @id;" [ "@id", box (CallId.toText id) ] (fun reader ->
            Serialization.decode<CallMetadata> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    let toolApprovalIn transaction call =
        callMetadataIn transaction call |> Option.bind _.approval

    let setToolApprovalIn transaction call (approval: ToolApproval) =
        execute
            transaction
            $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.approval}', json(@approval)) AS BLOB) WHERE id = @id;"
            [ "@id", box (CallId.toText call); "@approval", Database.json approval ]
        |> ignore

    /// Reconstruct authority from retained arguments and the recorded workspace and launch references.
    let private hostReferencesIn transaction id =
        callMetadataIn transaction id
        |> Option.map (fun metadata -> metadata.host_workspace, metadata.host_launch)
        |> Option.defaultWith (fun () -> Dispatch.reject "Call not found.")

    /// Reconstruct authority from retained arguments, with exactly one launch reference.
    let hostActionIn transaction id =
        let launchIn id =
            let call, _ = callIn transaction id
            let workspace, launch = hostReferencesIn transaction id

            match call.target, workspace, launch with
            | CallTarget.Tool(tool, _), Some workspace, None when tool.name = "shell" ->
                call, HostExecutionRequest.decode tool.arguments |> Dispatch.rejectOnError, workspace
            | _ -> Dispatch.reject "Expected a retained host launch."

        let _, launch = hostReferencesIn transaction id

        match launch with
        | None ->
            let _, request, workspace = launchIn id
            HostExecutionAction.Run(request, workspace)
        | Some launch ->
            let call, _ = callIn transaction id
            let origin, request, workspace = launchIn launch

            match call.target with
            | CallTarget.Tool(tool, _) when tool.name = "shell" && origin.session = call.session ->
                let input, reason =
                    HostExecutionRequest.decodeInput tool.arguments |> Dispatch.rejectOnError

                HostExecutionAction.Input(launch, { request with reason = reason }, workspace, input)
            | _ -> Dispatch.reject "Expected input for a retained host launch in this Session."

    let authorizationActionIn transaction id =
        let scope = callMetadataIn transaction id |> Option.bind _.tool_authority

        match scope with
        | Some authorization ->
            let call, _ = callIn transaction id

            match call.target with
            | CallTarget.Tool(request, _) when request.name = authorization.authority.declaration.name ->
                AuthorizationAction.Tool(authorization, request)
            | _ -> Dispatch.reject "Authorization does not match the retained tool."
        | None -> AuthorizationAction.Host(hostActionIn transaction id)

    let pendingQuestionDataIn transaction session maximum =
        match ControlState.boundary (dispatchControlsIn transaction session) with
        | CancelBoundary.Everything -> []
        | CancelBoundary.Through stopped ->
            query
                transaction
                $"SELECT c.payload FROM calls c JOIN observations a ON a.id = c.id WHERE c.session_id = @session AND c.position > @stopped AND ((c.state = 'settled' AND json_extract(c.metadata, '%s{StorePath.Call.name}') = @questionTool AND json_extract(a.metadata, '%s{StorePath.Observation.outcome}') = 'returned') OR (c.state = 'running' AND json_extract(c.metadata, '%s{StorePath.Call.approvalStatus}') = 'awaiting_user')) AND json_extract(c.metadata, '%s{StorePath.Call.answerEntry}') IS NULL AND c.payload IS NOT NULL ORDER BY c.position LIMIT @limit;"
                [ "@questionTool", box UserQuestions.toolName
                  "@limit", box maximum
                  "@session", box (SessionId.toText session)
                  "@stopped", box stopped ]
                (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0))
            |> List.map (fun call ->
                match call.target with
                | CallTarget.Tool _ when toolApprovalIn transaction call.id |> Option.isSome ->
                    AuthorizationAction.question call.id (authorizationActionIn transaction call.id)
                | CallTarget.Tool(tool, _) -> UserQuestions.decodeTool call.id tool |> Stored.corruptOnError
                | _ -> invalidOp "Invalid retained question.")

    let pendingQuestionsIn transaction session =
        pendingQuestionDataIn transaction session UserQuestions.maximumPending
        |> List.map (fun question ->
            let preview = ContentPreview.text 256L question.text

            {| question_id = CallId.toText question.id
               question = preview
               truncated = preview <> question.text |})

    let presentationEpochIn transaction session =
        let binding = (effectiveSessionIn transaction session |> Option.get).binding

        let bindingDigest =
            Serialization.encode binding |> ContentDigest.compute |> ContentDigest.toText

        let summary =
            query
                transaction
                "SELECT id FROM entries WHERE session_id = @session AND kind = 'summary' AND retired = 0 ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead
            |> Option.defaultValue "initial"

        let restored =
            query
                transaction
                "SELECT id FROM entries WHERE session_id = @session AND kind = 'notice' AND meaning_digest = 'restore' ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead

        let questions =
            pendingQuestionsIn transaction session
            |> List.map _.question_id
            |> Canonical.encodeFields
            |> Utf8.encode
            |> ContentDigest.compute
            |> ContentDigest.toText

        let epoch =
            restored
            |> Option.map (fun id -> summary + ":restore:" + id)
            |> Option.defaultValue summary
            |> fun epoch ->
                epoch
                + ":questions:"
                + questions
                + ":binding:"
                + bindingDigest
                + ":stop:"
                + CancelBoundary.key (ControlState.boundary (dispatchControlsIn transaction session))

        let epoch =
            match sessionIn transaction session |> Option.bind _.assignment with
            | None -> epoch
            | Some assignment -> epoch + ":assignment:" + CallId.toText assignment.call

        match
            query
                transaction
                "SELECT payload FROM goals WHERE session_id = @session AND payload IS NOT NULL;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead
        with
        | None -> epoch
        | Some goal ->
            epoch
            + ":goal:"
            + string<int64> goal.revision
            + ":"
            + string<bool> (Goal.isOpen goal)

    let validateBinding transaction session binding =
        if (effectiveSessionIn transaction session |> Option.get).binding <> binding then
            raise (DispatchException DispatchError.StaleRequest)

    let validateCancellation transaction session expected =
        requireAdmission transaction

        expected
        |> Option.iter (fun position ->
            if ControlState.boundary (dispatchControlsIn transaction session) <> position then
                raise (DispatchException DispatchError.StaleRequest))

    let validatePresentation transaction session =
        let presented =
            scalar
                transaction
                "SELECT presentation_epoch FROM sessions WHERE id = @session;"
                [ "@session", box (SessionId.toText session) ]

        if
            not (isNull presented || presented = box DBNull.Value)
            && presented <> box (presentationEpochIn transaction session)
        then
            raise (DispatchException DispatchError.StaleRequest)

    let unobservedToolStates transaction session =
        query transaction """
            SELECT c.state FROM calls c JOIN calls parent ON parent.id = c.parent_id
            WHERE c.session_id = @session AND c.kind = 'tool' AND c.initial_result = 0
              AND parent.kind = 'model' AND c.position > (SELECT path_position FROM sessions WHERE id = @session);
            """ [ "@session", box (SessionId.toText session) ] (fun reader -> reader.GetString 0)

    let hasUnobservedToolResults transaction session =
        not (unobservedToolStates transaction session).IsEmpty

    let validateTurnInputs transaction (request: TurnRequest) =
        if hasUnobservedToolResults transaction request.session then
            Dispatch.reject "The previous model response still has tools without an initial result."

        validatePresentation transaction request.session

        if
            request.inputs.IsEmpty
            || (request.inputs |> List.distinct).Length <> request.inputs.Length
        then
            Dispatch.reject "A turn requires distinct ready Inputs."

        let inputs =
            request.inputs
            |> List.map (fun id ->
                query
                    transaction
                    "SELECT payload FROM entries WHERE id = @id AND session_id = @session AND consumed_by IS NULL AND retired = 0;"
                    [ "@id", box (EntryId.toText id)
                      "@session", box (SessionId.toText request.session) ]
                    (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                |> List.tryHead
                |> Option.defaultWith (fun () -> Dispatch.reject "Turn input is no longer ready."))

        let expected = Transcript.appendInputs [] inputs

        if
            request.conversation.Length < expected.Length
            || List.skip (request.conversation.Length - expected.Length) request.conversation
               <> expected
        then
            Dispatch.reject "Request must end with its exact ready Inputs, with native results first."

    let enqueueTool transaction (call: Call) =
        match call.target with
        | CallTarget.Tool _ -> recordCall transaction call
        | _ -> Dispatch.reject "Only tool invocations can be queued."

    let private toolPermitted transaction controls (call: Call) =
        ControlState.permitsDispatch controls && not (callCancelled transaction call)

    let readyToolsIn transaction session controls =
        if ControlState.permitsDispatch controls then
            query
                transaction
                "SELECT payload FROM calls WHERE session_id = @session AND kind = 'tool' AND state = 'admitted' ORDER BY position;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0))
            |> List.filter (toolPermitted transaction controls)
        else
            []

    let toolReadinessIn transaction (call: Call) =
        match call.target with
        | CallTarget.Model -> ToolReadiness.Blocked "Model requests do not use the tool queue."
        | CallTarget.Tool _ ->
            let _, state = callIn transaction call.id

            match state with
            | CallState.Running -> ToolReadiness.Running
            | CallState.Settled -> ToolReadiness.Settled
            | CallState.Admitted ->
                let controls = dispatchControlsIn transaction call.session

                if not (toolPermitted transaction controls call) then
                    ToolReadiness.Blocked "Session does not permit dispatch."
                else
                    ToolReadiness.Ready
            | _ -> ToolReadiness.Blocked "Tool is not eligible to start."

    let private checkOperationCapacity transaction resources =
        if resources.consumesSlot then
            let count =
                scalar transaction "SELECT COUNT(*) FROM calls WHERE state = 'running' AND consumes_slot = 1;" []
                |> unbox<int64>

            if count >= int64 transaction.limits.maxRunningCalls then
                Dispatch.reject "Running operation capacity is full."

    // This is one observation record per invocation, not a retry or scheduling entity.
    let private recordStart transaction (call: Call) request reservation now =
        let observation =
            { id = call.id
              position = nextPosition transaction
              startedAt = Some now
              request = request
              completion = None
              usage = ModelUsage.unknown }

        execute
            transaction
            "INSERT INTO observations(id, position, request_position, completed, charge, purpose, metadata, payload) VALUES (@id, @position, @request_position, 0, @charge, @purpose, @metadata, @payload);"
            [ "@id", box (CallId.toText observation.id)
              "@call", box (CallId.toText call.id)
              "@position", box observation.position
              "@request_position",
              (if request.IsSome then
                   box observation.position
               else
                   box System.DBNull.Value)
              "@charge", box reservation
              "@purpose",
              request
              |> Option.map (fun value ->
                  match value.purpose with
                  | ModelPurpose.Respond -> "respond"
                  | ModelPurpose.Compact _ -> "compact")
              |> Database.optionalText
              "@metadata", Database.blob (observationMetadata transaction observation)
              "@payload", Database.blob observation ]
        |> ignore

        recordObservationEvidence transaction observation
        observation

    let modelInFlightIn transaction session =
        scalar
            transaction
            "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state = 'running';"
            [ "@session", box (SessionId.toText session) ]
        |> unbox<int64> > 0L

    /// Logical reservations and unfinished adapter tasks share one provider limit.
    let providerCapacityIn transaction =
        let reserved =
            query transaction "SELECT id FROM calls WHERE kind = 'model' AND state = 'running';" [] (fun reader ->
                CallId.tryParse (reader.GetString 0)
                |> Result.mapError _.Message
                |> Stored.corruptOnError)
            |> Set.ofList

        Set.union reserved transaction.providerCalls |> Set.count < transaction.limits.maxProviderTurns

    let beginModelIn transaction (anchor: ContextAnchor option) (call: Call) (request: TurnRequest) now =
        if call.target <> CallTarget.Model then
            Dispatch.reject "Expected a model step."

        let controls = dispatchControlsIn transaction call.session

        if not (ControlState.permitsDispatch controls) then
            Dispatch.reject "Session does not permit model execution."

        if modelInFlightIn transaction call.session then
            Dispatch.reject "Session already has a model request in flight."

        checkOperationCapacity transaction call.resources

        if not (providerCapacityIn transaction) then
            Dispatch.reject "Provider capacity is full."

        let usedAnchor, breakdown = Context.breakdownWith anchor request
        let output = transaction.limits.maxOutputTokens

        if
            controls.budget
            |> Option.exists (fun budget ->
                let charged = budgetUsageIn transaction call.session
                not (Context.fits (budget - min budget charged) breakdown.total output))
        then
            raise (DispatchException DispatchError.BudgetInsufficient)

        recordCall transaction call

        for input in request.inputs do
            execute
                transaction
                "UPDATE entries SET dispatched_by = COALESCE(dispatched_by, @call) WHERE id = @input;"
                [ "@call", box (CallId.toText call.id); "@input", box (EntryId.toText input) ]
            |> ignore

        let reservation = Context.addTokens breakdown.total output

        let observation =
            recordStart transaction call (Some(ModelRequestRecord.ofRequest request)) reservation now

        let details: RequestDiagnostics =
            { estimator =
                if usedAnchor then
                    Context.anchoredEstimatorName
                else
                    Context.estimatorName
              input = breakdown
              output_allowance = output
              conversation_items = request.conversation.Length
              native_envelopes = request.envelopes.Length }

        execute
            transaction
            $"UPDATE observations SET metadata = CAST(json_set(metadata, '%s{StorePath.Observation.requestDiagnostics}', json(@details)) AS BLOB) WHERE id = @id;"
            [ "@id", box (CallId.toText call.id); "@details", Database.json details ]
        |> ignore

        observation

    let startToolIn transaction (call: Call) now =
        requireAdmission transaction

        match toolReadinessIn transaction call with
        | ToolReadiness.Ready -> ()
        | ToolReadiness.Blocked reason -> Dispatch.reject reason
        | _ -> Dispatch.reject "Tool is not eligible to start."

        checkOperationCapacity transaction call.resources

        match call.resources.exclusionKey with
        | Some key ->
            let preceding =
                scalar
                    transaction
                    "SELECT COUNT(*) FROM calls WHERE exclusion_key = @key AND id <> @id AND (state = 'running' OR (state = 'admitted' AND position < @position));"
                    [ "@key", box key
                      "@id", box (CallId.toText call.id)
                      "@position", box call.position ]
                |> unbox<int64>

            if preceding > 0L then
                Dispatch.reject "Exclusion key is occupied."
        | None -> ()

        let changed =
            execute
                transaction
                "UPDATE calls SET state = 'running' WHERE id = @id AND kind = 'tool' AND state = 'admitted';"
                [ "@id", box (CallId.toText call.id) ]

        if changed <> 1 then
            Dispatch.reject "Tool is not eligible to start."

        recordStart transaction call None 0L now

    let observeUsageIn transaction observationId (reported: ModelUsage) =
        let observation = observationIn transaction observationId

        if observation.completedAt.IsNone && observation.request.IsSome then
            let usage = ModelUsage.merge observation.usage reported

            let input = usage.inputTokens |> Option.defaultValue 0L
            let output = usage.outputTokens |> Option.defaultValue 0L

            let lowerBound = Context.addTokens input output

            execute
                transaction
                "UPDATE observations SET metadata = @metadata, payload = @payload, charge = MAX(charge, @observed) WHERE id = @id AND completed = 0;"
                [ "@id", box (CallId.toText observationId)
                  "@metadata", Database.blob (observationMetadata transaction { observation with usage = usage })
                  "@payload", Database.blob { observation with usage = usage }
                  "@observed", box lowerBound ]
            |> ignore

    let completeIn transaction observationId outcome state now =
        let observation = observationIn transaction observationId

        if observation.completedAt.IsSome then
            Dispatch.reject "CallObservation already completed."

        let call, current = callIn transaction observation.id

        if current <> CallState.Running then
            Dispatch.reject "Call is no longer running."

        match call.target, outcome with
        | CallTarget.Model, CallOutcome.Returned(InvocationOutput.Tool _)
        | CallTarget.Tool _, CallOutcome.Returned(InvocationOutput.Model _) ->
            Dispatch.reject "Invocation output does not match its target."
        | _ -> ()

        let completed =
            { observation with
                position = nextPosition transaction
                completion = Some { at = now; outcome = outcome }
                usage =
                    (match outcome with
                     | CallOutcome.Returned(InvocationOutput.Model response) ->
                         ModelUsage.merge observation.usage response.usage
                     | _ -> observation.usage) }

        let changed =
            execute
                transaction
                "UPDATE observations SET position = @position, completed = 1, recorded_at = CAST(unixepoch('subsec') * 1000 AS INTEGER), metadata = @metadata, payload = @payload WHERE id = @id AND completed = 0;"
                [ "@position", box completed.position
                  "@metadata", Database.blob (observationMetadata transaction completed)
                  "@payload", Database.blob completed
                  "@id", box (CallId.toText completed.id) ]

        if changed <> 1 then
            invalidOp "CallObservation changed during completion."

        match outcome with
        | CallOutcome.Returned(InvocationOutput.Model _) ->
            match completed.usage.inputTokens, completed.usage.outputTokens with
            | Some input, Some output ->
                execute
                    transaction
                    "UPDATE observations SET charge = @charge WHERE id = @id;"
                    [ "@id", box (CallId.toText completed.id)
                      "@charge", box (Context.addTokens input output) ]
                |> ignore
            | _ -> ()
        | CallOutcome.Refused problem
        | CallOutcome.Failed problem
        | CallOutcome.Indeterminate problem when
            completed.usage = ModelUsage.unknown
            && problem.execution = ExecutionEvidence.NotStarted
            ->
            execute
                transaction
                "UPDATE observations SET charge = 0 WHERE id = @id;"
                [ "@id", box (CallId.toText completed.id) ]
            |> ignore
        | _ -> ()

        execute
            transaction
            "UPDATE calls SET state = @state WHERE id = @id;"
            [ "@state", box (CallState.key state); "@id", box (CallId.toText call.id) ]
        |> ignore

        match toolApprovalIn transaction call.id with
        | Some approval when ApprovalStatus.isOpen approval.status ->
            setToolApprovalIn
                transaction
                call.id
                { approval with
                    status =
                        if callCancelled transaction call then
                            ApprovalStatus.Cancelled
                        else
                            ApprovalStatus.Failed
                    rationale = "The invocation ended before approval completed."
                    position = completed.position }
        | _ -> ()

        recordObservationEvidence transaction completed
        call, completed

    /// Text content that can fail the content limits; use it when the text includes caller input.
    let tryContent limits text =
        ExactText.tryCreate limits.maxInlineUtf8Bytes text
        |> Result.mapError _.Message
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ ContentPart.Text text ]
            |> Result.mapError _.Message)

    /// Text content from runtime-authored text, whose failure to fit the limits is a broken invariant.
    let content limits text =
        tryContent limits text |> Stored.corruptOnError

    /// Diagnostic text that may include external text. Text over the inline limit keeps its start
    /// and states how many bytes were omitted, so the notice always satisfies the content limits.
    let notice limits text =
        match tryContent limits text with
        | Ok content -> content
        | Error _ ->
            // External text can hold lone surrogates; replace them instead of failing the write.
            let bytes = Text.Encoding.UTF8.GetBytes text
            let marker (omitted: int) = $"\n[omitted %d{omitted} bytes]"
            let reserved = (Utf8.encode (marker bytes.Length)).Length
            let budget = int (min limits.maxInlineUtf8Bytes (int64 Int32.MaxValue)) - reserved
            let mutable cut = max 0 (min budget bytes.Length)

            while cut > 0 && cut < bytes.Length && bytes[cut] &&& 0xC0uy = 0x80uy do
                cut <- cut - 1

            let kept = Text.Encoding.UTF8.GetString bytes[.. cut - 1]
            tryContent limits (kept + marker (bytes.Length - cut)) |> Stored.corruptOnError

    let boundedModelOutcomeIn transaction limits observationId outcome =
        match outcome with
        | CallOutcome.Returned response ->
            match Admission.response limits response with
            | Ok() -> outcome
            | Error reason ->
                observeUsageIn transaction observationId response.usage

                let detail =
                    "Model output was not admitted or retained. "
                    + reason
                    + " Pending input remains available. Resume after correcting the cause."

                CallOutcome.Failed(
                    Problem.contentLimit (content limits (ContentPreview.text limits.maxInlineUtf8Bytes detail))
                )
        | _ -> outcome

    /// Prefix each history query with this CTE and bind @session to its sole source Session.
    let selectedHistorySql =
        """
        WITH RECURSIVE history_segments(path_id, cutoff) AS (
            SELECT p.id, COALESCE((SELECT MAX(ordinal) + 1 FROM conversation_items WHERE path_id = p.id), p.parent_count)
            FROM sessions s JOIN conversation_paths p ON p.id = s.history_path WHERE s.id = @session
            UNION ALL
            SELECT p.parent_id, MIN(h.cutoff, p.parent_count)
            FROM history_segments h JOIN conversation_paths p ON p.id = h.path_id
            WHERE p.parent_id IS NOT NULL AND MIN(h.cutoff, p.parent_count) > 0
        ), session_history AS (
            SELECT @session AS session_id, i.ordinal, i.input_id, i.observation_id, i.item_index, i.turn_start
            FROM history_segments h JOIN conversation_items i ON i.path_id = h.path_id AND i.ordinal < h.cutoff
        )
        """

    let historyLength transaction session =
        scalar
            transaction
            """
            SELECT COALESCE((SELECT MAX(ordinal) + 1 FROM conversation_items WHERE path_id = p.id), p.parent_count)
            FROM sessions s JOIN conversation_paths p ON p.id = s.history_path WHERE s.id = @session;
            """
            [ "@session", box (SessionId.toText session) ]
        |> unbox<int64>

    let appendHistoryInput transaction session (input: Input) =
        execute
            transaction
            (selectedHistorySql
             + """
            INSERT INTO conversation_items(path_id, ordinal, input_id)
            SELECT history_path, @ordinal, @input FROM sessions WHERE id = @session
            AND NOT EXISTS(SELECT 1 FROM session_history WHERE session_id = @session AND input_id = @input);
            """)
            [ "@session", box (SessionId.toText session)
              "@ordinal", box (historyLength transaction session)
              "@input", box (EntryId.toText input.id) ]
        |> ignore

    let derivedInput transaction session sourceCall suffix kind body =
        if (sessionIn transaction session).IsNone then
            Dispatch.reject "Session not found."

        let input =
            { id =
                EntryId.derive [ CallId.toText sourceCall; suffix ]
                |> Result.mapError _.Message
                |> Stored.corruptOnError
              session = session
              position = nextPosition transaction
              source = InputSource.Call sourceCall
              kind = kind
              content = body }

        appendInput transaction input (ContentDigest.compute (Serialization.encode input) |> ContentDigest.toText)

        let controls = dispatchControlsIn transaction session
        let call, _ = callIn transaction sourceCall

        if callAuthorityCancelled transaction call then
            let sql =
                match kind with
                | InputKind.ToolResult _ when not (ControlState.ended controls) ->
                    "UPDATE entries SET useful = 0 WHERE id = @id;"
                | _ -> "UPDATE entries SET retired = 1 WHERE id = @id;"

            execute transaction sql [ "@id", box (EntryId.toText input.id) ] |> ignore

        let pathPosition =
            scalar
                transaction
                "SELECT path_position FROM sessions WHERE id = @session;"
                [ "@session", box (SessionId.toText session) ]
            |> unbox<int64>

        if call.position < pathPosition then
            execute
                transaction
                "UPDATE entries SET retired = 1, useful = 0 WHERE id = @id;"
                [ "@id", box (EntryId.toText input.id) ]
            |> ignore
        else
            match kind with
            | InputKind.ToolResult _ -> appendHistoryInput transaction session input
            | _ -> ()

        input

    let deliverToolResult transaction (call: Call) completionSuffix body =
        match call.target with
        | CallTarget.Tool(_, Some providerCallId) ->
            let initial =
                scalar
                    transaction
                    "SELECT initial_result FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id) ]
                |> unbox<int64>

            let kind, suffix =
                if initial = 0L then
                    InputKind.ToolResult providerCallId, "initial"
                else
                    InputKind.Observation, completionSuffix

            let input = Some(derivedInput transaction call.session call.id suffix kind body)

            execute
                transaction
                "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                [ "@id", box (CallId.toText call.id) ]
            |> ignore

            input
        | _ -> None

    let settleCancelledCalls transaction contentLimits sessionId now =
        execute
            transaction
            $"UPDATE entries SET useful = 0, retired = CASE WHEN kind IN ('result', 'presentation') THEN retired ELSE 1 END WHERE session_id = @session AND consumed_by IS NULL AND json_extract(metadata, '%s{StorePath.Entry.parent}') IN (SELECT id FROM calls WHERE cancelled = @revoked);"
            [ "@session", box (SessionId.toText sessionId)
              "@revoked", box (CallCancellation.key CallCancellation.AuthorityRevoked) ]
        |> ignore

        let unstarted =
            query
                transaction
                "SELECT payload, state FROM calls WHERE session_id = @session AND cancelled <> @active AND state IN ('admitted', 'blocked');"
                [ "@session", box (SessionId.toText sessionId)
                  "@active", box (CallCancellation.key CallCancellation.Active) ]
                (fun reader ->
                    Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                    (CallState.ofKey (reader.GetString 1) |> Stored.corruptOnError))

        for call, state in unstarted do
            if state = CallState.Admitted then
                let observation =
                    { id = call.id
                      position = nextPosition transaction

                      startedAt = None
                      request = None
                      usage = ModelUsage.unknown
                      completion =
                        Some(
                            { at = now
                              outcome =
                                CallOutcome.Refused(
                                    Problem.create (content contentLimits "Cancelled before dispatch.")
                                    |> Problem.notStarted
                                ) }
                        ) }

                execute
                    transaction
                    "INSERT INTO observations(id, position, completed, metadata, payload) VALUES (@id, @position, 1, @metadata, @payload);"
                    [ "@id", box (CallId.toText observation.id)
                      "@call", box (CallId.toText call.id)
                      "@position", box observation.position
                      "@metadata", Database.blob (observationMetadata transaction observation)
                      "@payload", Database.blob observation ]
                |> ignore

                recordObservationEvidence transaction observation

            if state <> CallState.Blocked || call.target = CallTarget.Model then
                execute
                    transaction
                    "UPDATE calls SET state = 'settled' WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id) ]
                |> ignore

        let unpaired =
            query
                transaction
                "SELECT payload, state FROM calls WHERE session_id = @session AND cancelled <> @active AND kind = 'tool' AND initial_result = 0;"
                [ "@session", box (SessionId.toText sessionId)
                  "@active", box (CallCancellation.key CallCancellation.Active) ]
                (fun reader ->
                    Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                    (CallState.ofKey (reader.GetString 1) |> Stored.corruptOnError))

        for call, state in unpaired do
            match call.target with
            | CallTarget.Tool(_, Some providerCallId) ->
                let kind, detail =
                    if state = CallState.Settled then
                        InputKind.ToolResult providerCallId, "Cancelled before dispatch."
                    else
                        InputKind.ToolResult providerCallId,
                        "Execution was interrupted. Existing effects remain unknown until observed; no automatic replay will occur."

                derivedInput
                    transaction
                    sessionId
                    call.id
                    "initial"
                    kind
                    (content contentLimits ("Call " + CallId.toText call.id + ": " + detail))
                |> ignore

                execute
                    transaction
                    "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id) ]
                |> ignore
            | _ -> ()

    let cancelCalls transaction contentLimits sessionId now (revision: int64 option) =
        execute
            transaction
            "UPDATE calls SET cancelled = @revoked WHERE session_id = @session AND (@revision IS NULL OR goal_revision = @revision);"
            [ "@session", box (SessionId.toText sessionId)
              "@revoked", box (CallCancellation.key CallCancellation.AuthorityRevoked)
              "@revision", revision |> Option.map box |> Option.defaultValue (box DBNull.Value) ]
        |> ignore

        settleCancelledCalls transaction contentLimits sessionId now

    let cancelSessionWork transaction contentLimits sessionId now =
        execute
            transaction
            "UPDATE entries SET retired = CASE WHEN @ended = 0 AND kind IN ('result', 'presentation', 'notice', 'message', 'context_only') THEN retired ELSE 1 END, useful = CASE WHEN @ended = 0 AND kind = 'message' THEN useful ELSE 0 END WHERE session_id = @session AND consumed_by IS NULL;"
            [ "@session", box (SessionId.toText sessionId)
              "@ended",
              box (
                  if ControlState.ended (dispatchControlsIn transaction sessionId) then
                      1
                  else
                      0
              ) ]
        |> ignore

        cancelCalls transaction contentLimits sessionId now None
