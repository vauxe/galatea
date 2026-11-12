namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<RequireQualifiedAccess>]
type ConversationPayload =
    | Input of Input
    | Control of ControlRecord
    | Call of Call * string
    | CallObservation of CallObservation
    | Unavailable

/// The record family of one history row. Its key prefixes record identities.
[<RequireQualifiedAccess>]
type ConversationKind =
    | Input
    | Control
    | Call
    | Observation

module ConversationKind =
    let key =
        function
        | ConversationKind.Input -> "input"
        | ConversationKind.Control -> "control"
        | ConversationKind.Call -> "call"
        | ConversationKind.Observation -> "observation"

    let tryOfKey =
        function
        | "input" -> Some ConversationKind.Input
        | "control" -> Some ConversationKind.Control
        | "call" -> Some ConversationKind.Call
        | "observation" -> Some ConversationKind.Observation
        | _ -> None

type ConversationRecord =
    { kind: ConversationKind
      id: string
      position: int64
      recordedAt: int64
      startsTurn: bool
      inputState: string option
      includedInputs: EntryId list
      call: Call option
      purpose: CallPurpose option
      approval: ToolApproval option
      payload: ConversationPayload }

type internal ConversationCursor =
    { filter: string
      snapshot: int64
      before: int64 }

/// A detached history page. Trimming retains its original snapshot and query.
type ConversationPage
    internal
    (cursor: ConversationCursor, anchor: int64 option, entries: ConversationRecord list, continuation: string option) =
    member _.snapshot = cursor.snapshot
    member _.entries = entries
    member _.continuation = continuation

    /// First pages stay centered on their anchor; continuation pages retain their newest records.
    member this.Take(count) =
        if count < 1 then
            invalidArg "count" "A conversation page must retain at least one record."

        if count >= entries.Length then
            this
        else
            let skip =
                anchor
                |> Option.map (fun position ->
                    let newer =
                        entries
                        |> List.takeWhile (fun entry -> entry.position > position)
                        |> List.length

                    max 0 (min (entries.Length - count) (newer - count / 2)))
                |> Option.defaultValue 0

            let retained = entries |> List.skip skip |> List.take count

            let next =
                { cursor with
                    before = (List.last retained).position }

            let continuation =
                if skip + count = entries.Length then
                    continuation
                else
                    Some(Serialization.encode next |> Convert.ToBase64String)

            ConversationPage(cursor, anchor, retained, continuation)

[<AutoOpen>]
module HistoryStore =
    let private readRecord (reader: Microsoft.Data.Sqlite.SqliteDataReader) =
        let kind =
            ConversationKind.tryOfKey (reader.GetString 0)
            |> Option.defaultWith (fun () -> Stored.corrupt "Unknown conversation record kind.")

        let payload =
            if reader.IsDBNull 4 then
                ConversationPayload.Unavailable
            else
                let bytes = reader.GetFieldValue<byte[]> 4

                match kind with
                | ConversationKind.Input -> ConversationPayload.Input(Serialization.decode<Input> bytes)
                | ConversationKind.Control -> ConversationPayload.Control(Serialization.decode<ControlRecord> bytes)
                | ConversationKind.Call ->
                    ConversationPayload.Call(Serialization.decode<Call> bytes, reader.GetString 5)
                | ConversationKind.Observation ->
                    ConversationPayload.CallObservation(Serialization.decode<CallObservation> bytes)

        { kind = kind
          id = reader.GetString 1
          position = reader.GetInt64 2
          recordedAt = reader.GetInt64 3
          inputState =
            if kind = ConversationKind.Input then
                Some(reader.GetString 5)
            else
                None
          startsTurn = reader.GetInt64(9) <> 0L
          includedInputs = []
          call =
            match payload with
            | ConversationPayload.Call(call, _) -> Some call
            | _ when reader.IsDBNull 6 -> None
            | _ -> Some(Serialization.decode<Call> (reader.GetFieldValue<byte[]> 6))
          purpose =
            if reader.IsDBNull 7 then
                None
            else
                CallPurpose.tryOfKey (reader.GetString 7)
                |> Option.orElseWith (fun () -> Stored.corrupt "Unknown Call purpose.")

          approval =
            if reader.IsDBNull 8 then
                None
            else
                Some(Serialization.decode<ToolApproval> (Utf8.encode (reader.GetString 8)))
          payload = payload }

    let private withInputs transaction records =
        let calls =
            records
            |> List.filter (fun record -> record.kind = ConversationKind.Call)
            |> List.map _.id

        if calls.IsEmpty then
            records
        else
            let inputs =
                query
                    transaction
                    "SELECT dispatched_by, id FROM entries WHERE dispatched_by IN (SELECT value FROM json_each(@calls)) ORDER BY position;"
                    [ "@calls", box (calls |> Serialization.encode |> Utf8.decode) ]
                    (fun reader ->
                        reader.GetString 0,
                        (EntryId.tryParse (reader.GetString 1)
                         |> Result.mapError _.Message
                         |> Stored.corruptOnError))
                |> List.groupBy fst
                |> List.map (fun (call, entries) -> call, entries |> List.map snd)
                |> Map.ofList

            records
            |> List.map (fun record ->
                if record.kind = ConversationKind.Call then
                    { record with
                        includedInputs = inputs.TryFind record.id |> Option.defaultValue [] }
                else
                    record)

    type Store with
        member internal this.RequestContext(session: Session) =
            this.TransactDispatch(fun transaction ->
                validateBinding transaction session.id session.binding

                let inputs =
                    query
                        transaction
                        "SELECT payload FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 ORDER BY position;"
                        [ "@session", box (SessionId.toText session.id) ]
                        (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))

                let history, envelopes = SessionContext.read transaction session.id
                let hasGoal = GoalRecords.read transaction session.id |> Option.exists Goal.isOpen
                inputs, history, envelopes, hasGoal)

        /// Read an editable user input from the selected path, including shared fork prefixes.
        member this.RewindInput(session: SessionId, input: EntryId) =
            this.Transact(fun transaction ->
                ConversationPath.boundary transaction session (Some input) |> ignore

                query
                    transaction
                    "SELECT payload FROM entries WHERE id = @input AND payload IS NOT NULL;"
                    [ "@input", box (EntryId.toText input) ]
                    (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                |> List.tryHead
                |> Option.defaultWith (fun () -> Dispatch.reject "Original input is unavailable."))

        member this.ConversationRecord(identity: string, ?session: SessionId) =
            this.Transact(fun transaction ->
                if String.IsNullOrWhiteSpace identity || identity.Length > 256 then
                    Dispatch.reject "Conversation record identity is invalid."

                let kind, identity =
                    match identity.Split(':', 2) with
                    | [| kind; id |] when (ConversationKind.tryOfKey kind).IsSome -> kind, id
                    | _ -> "", identity

                query
                    transaction
                    (selectedHistorySql
                     + """
                    SELECT kind, id, position, recorded_at, payload, state, call_payload, purpose, approval,
                           EXISTS(SELECT 1 FROM session_history h WHERE h.input_id = records.id AND h.turn_start IS NOT NULL)
                    FROM (
                        SELECT CASE WHEN i.kind = 'control' THEN 'control' ELSE 'input' END AS kind, i.id, i.position, i.recorded_at, i.payload, CASE WHEN i.retired = 1 THEN 'withdrawn' WHEN i.dispatched_by IS NOT NULL THEN 'included' ELSE 'pending' END AS state, NULL AS call_payload, NULL AS purpose, NULL AS approval FROM entries i WHERE (@session IS NULL OR i.session_id = @session) OR EXISTS(SELECT 1 FROM session_history h WHERE h.input_id = i.id)
                        UNION ALL
                        SELECT 'call', c.id, c.position, c.recorded_at, c.payload, c.state, c.payload, json_extract(c.metadata, '$.purpose'), json_extract(c.metadata, '$.approval') FROM calls c WHERE (@session IS NULL OR c.session_id = @session
                          OR EXISTS(SELECT 1 FROM session_history h LEFT JOIN entries i ON i.id = h.input_id
                                    WHERE h.observation_id = c.id OR json_extract(i.metadata, '$.parent') = c.id))
                        UNION ALL
                        SELECT 'observation', a.id, a.position, a.recorded_at, a.payload, '', c.payload, json_extract(c.metadata, '$.purpose'), json_extract(c.metadata, '$.approval') FROM observations a JOIN calls c ON c.id = a.id WHERE (@session IS NULL OR c.session_id = @session
                          OR EXISTS(SELECT 1 FROM session_history h LEFT JOIN entries i ON i.id = h.input_id
                                    WHERE h.observation_id = c.id OR json_extract(i.metadata, '$.parent') = c.id)) AND a.completed = 1
                    ) records WHERE id = @id AND (@kind = '' OR kind = @kind) ORDER BY position DESC LIMIT 1;
                    """)
                    [ "@session", session |> Option.map SessionId.toText |> Database.optionalText
                      "@id", box identity
                      "@kind", box kind ]
                    readRecord
                |> withInputs transaction
                |> List.tryHead)

        /// Model-visible payload only; never returns provider envelopes or request configuration.
        member this.RetainedEntryParts(identity: string) =
            this.ConversationRecord(identity)
            |> Result.bind (function
                | None -> Error "Entry is unavailable."
                | Some record ->
                    let contents =
                        match record.payload with
                        | ConversationPayload.Input input ->
                            match input.kind with
                            | InputKind.Message
                            | InputKind.ToolResult _
                            | InputKind.Observation
                            | InputKind.ContextOnly _ -> Some [ input.content ]
                            | _ -> None
                        | ConversationPayload.CallObservation observation ->
                            match observation.outcome with
                            | Some(CallOutcome.Returned(InvocationOutput.Model response)) ->
                                response.items
                                |> List.choose (function
                                    | ModelItem.Text body -> Some body
                                    | _ -> None)
                                |> Some
                            | Some(CallOutcome.Returned(InvocationOutput.Tool body)) -> Some(Option.toList body)
                            | Some(CallOutcome.Failed problem)
                            | Some(CallOutcome.Refused problem)
                            | Some(CallOutcome.Indeterminate problem) -> Some [ problem.detail ]
                            | None -> None
                        | _ -> None

                    match contents with
                    | Some contents -> Ok(contents |> List.collect AgentContent.parts)
                    | None -> Error "Entry has no available model-visible payload.")

        member this.ConversationPage
            (
                session: SessionId,
                queryText: string option,
                anchor: string option,
                identity: string option,
                cursorText: string option,
                pageSize: int,
                ?after: int64,
                ?through: int64
            ) =
            this.Transact(fun transaction ->
                if pageSize < 1 || pageSize > 32 then
                    Dispatch.reject "Conversation page size must be between 1 and 32."

                if queryText |> Option.exists (fun value -> value.Length > 256) then
                    Dispatch.reject "Conversation search is too long."

                let pathPosition =
                    scalar
                        transaction
                        "SELECT path_position FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText session) ]
                    |> unbox<int64>

                let filter =
                    Serialization.encode (session, queryText, anchor, identity, after, pathPosition)
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                let maximum =
                    scalar transaction "SELECT next_position - 1 FROM metadata WHERE id = 1;" []
                    |> unbox<int64>

                if after |> Option.exists (fun position -> position < 0L || position > maximum) then
                    Dispatch.reject "History lower boundary is outside retained history positions."

                if
                    through
                    |> Option.exists (fun position -> position < defaultArg after 0L || position > maximum)
                then
                    Dispatch.reject "History upper boundary is outside the requested range."

                let parsed =
                    cursorText
                    |> Option.map (fun value ->
                        let cursor = Serialization.decodeCursor<ConversationCursor> "Conversation" value

                        if
                            cursor.filter <> filter
                            || cursor.snapshot < 0L
                            || cursor.snapshot > maximum
                            || (through |> Option.exists ((<>) cursor.snapshot))
                            || cursor.snapshot < defaultArg after 0L
                            || cursor.before < 0L
                            || cursor.before > cursor.snapshot + 1L
                        then
                            Dispatch.reject "Conversation cursor does not match this query."

                        cursor)

                let snapshot =
                    parsed
                    |> Option.map _.snapshot
                    |> Option.defaultValue (defaultArg through maximum)

                if snapshot < pathPosition then
                    Dispatch.reject "Conversation path changed; refresh the Session before reading history."

                let parameters =
                    [ "@session", box (SessionId.toText session)
                      "@path", box pathPosition
                      "@audit", box (if queryText.IsSome || identity.IsSome then 1 else 0) ]

                let records =
                    selectedHistorySql
                    + """
                    , records AS (
                        SELECT CASE WHEN i.kind = 'control' THEN 'control' ELSE 'input' END AS kind, i.id, i.position, NULL AS owner FROM entries i
                        WHERE (i.session_id = @session AND (@audit = 1 OR i.kind = 'control' OR (i.position > @path AND (@path = 0 OR i.retired = 0 OR json_extract(i.metadata, '$.source') = 'user'))))
                           OR EXISTS(SELECT 1 FROM session_history h WHERE h.session_id = @session AND h.input_id = i.id)
                        UNION ALL
                        SELECT 'call', c.id, c.position, c.parent_id FROM calls c
                        WHERE (c.session_id = @session AND (@audit = 1 OR c.position > @path))
                           OR EXISTS(SELECT 1 FROM session_history h LEFT JOIN entries i ON i.id = h.input_id
                                     WHERE h.session_id = @session AND (h.observation_id = c.id OR json_extract(i.metadata, '$.parent') = c.id))
                        UNION ALL
                        SELECT 'observation', a.id, a.position, a.id FROM observations a JOIN calls c ON c.id = a.id
                        WHERE a.completed = 1 AND ((c.session_id = @session AND (@audit = 1 OR c.position > @path))
                           OR EXISTS(SELECT 1 FROM session_history h LEFT JOIN entries i ON i.id = h.input_id
                                     WHERE h.session_id = @session AND (h.observation_id = c.id OR json_extract(i.metadata, '$.parent') = c.id)))
                    )
                    """

                let before, anchorPosition =
                    match parsed, anchor with
                    | Some value, _ -> value.before, None
                    | None, None -> snapshot + 1L, None
                    | None, Some identity ->
                        let found =
                            query
                                transaction
                                (records
                                 + "SELECT position FROM records WHERE id = @id ORDER BY position DESC LIMIT 1;")
                                (parameters @ [ "@id", box identity ])
                                (fun reader -> reader.GetInt64 0)
                            |> List.tryHead
                            |> Option.defaultWith (fun () -> Dispatch.reject "Conversation anchor is unavailable.")

                        let newer =
                            query
                                transaction
                                (records
                                 + "SELECT position FROM records WHERE position > @anchor AND position <= @snapshot ORDER BY position LIMIT @limit;")
                                (parameters
                                 @ [ "@anchor", box found
                                     "@snapshot", box snapshot
                                     "@limit", box (pageSize / 2) ])
                                (fun reader -> reader.GetInt64 0)

                        newer
                        |> List.tryLast
                        |> Option.defaultValue found
                        |> fun position -> position + 1L, Some found

                let sql =
                    records
                    + """
                    , page AS MATERIALIZED (
                        SELECT kind, id, position FROM records
                        WHERE position < @before AND position <= @snapshot AND position > @after
                          AND (@id IS NULL OR id = @id OR owner = @id)
                        ORDER BY position DESC LIMIT @limit
                    )
                    SELECT p.kind, p.id, p.position, COALESCE(i.recorded_at, a.recorded_at, c.recorded_at),
                           CASE WHEN p.kind IN ('input', 'control') THEN i.payload WHEN p.kind = 'call' THEN c.payload ELSE a.payload END,
                           CASE WHEN p.kind = 'call' THEN c.state WHEN p.kind = 'observation' THEN '' WHEN i.retired = 1 THEN 'withdrawn' WHEN i.dispatched_by IS NOT NULL THEN 'included' ELSE 'pending' END,
                           c.payload, json_extract(c.metadata, '$.purpose'), json_extract(c.metadata, '$.approval'),
                           EXISTS(SELECT 1 FROM session_history h WHERE h.input_id = p.id AND h.turn_start IS NOT NULL)
                    FROM page p
                    LEFT JOIN entries i ON p.kind IN ('input', 'control') AND i.id = p.id
                    LEFT JOIN observations a ON p.kind = 'observation' AND a.id = p.id
                    LEFT JOIN calls c ON p.kind IN ('call', 'observation') AND c.id = p.id
                    ORDER BY p.position DESC;
                    """

                // Bound examined records, including searches with no matches.
                let scanLimit = if queryText.IsSome then 128 else pageSize + 1

                let scanned =
                    query
                        transaction
                        sql
                        (parameters
                         @ [ "@before", box before
                             "@snapshot", box snapshot
                             "@after", box (defaultArg after 0L)
                             "@id", Database.optionalText identity
                             "@limit", box scanLimit ])
                        (fun reader ->
                            let matches =
                                match queryText with
                                | None -> true
                                | Some text ->
                                    not (reader.IsDBNull 4)
                                    && (Utf8.decode (reader.GetFieldValue<byte[]> 4))
                                        .Contains(text, StringComparison.Ordinal)

                            reader.GetInt64 2, if matches then Some(readRecord reader) else None)

                let entries = scanned |> List.choose snd
                let page = entries |> List.truncate pageSize |> withInputs transaction

                let continuation =
                    (if entries.Length > pageSize then
                         Some((List.last page).position)
                     elif queryText.IsSome && scanned.Length = scanLimit then
                         scanned |> List.tryLast |> Option.map fst
                     else
                         None)
                    |> Option.map (fun before ->
                        { filter = filter
                          snapshot = snapshot
                          before = before }
                        |> Serialization.encode
                        |> Convert.ToBase64String)

                ConversationPage(
                    { filter = filter
                      snapshot = snapshot
                      before = before },
                    anchorPosition,
                    page,
                    continuation
                ))

        member this.IsCurrentPathCall(call: Call) =
            this.Transact(fun transaction ->
                let position =
                    scalar
                        transaction
                        "SELECT path_position FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText call.session) ]
                    |> unbox<int64>

                call.position > position)

        member this.CallCancelled(id) =
            this.Transact(fun transaction -> callIn transaction id |> fst |> callCancelled transaction)

        /// Report whether the Call's owning Session ended or the Call was cancelled.
        /// Failures return Error so callers do not mistake an unreadable Store for an ended Session.
        member this.CallOwnerStopped(callId: CallId) : Result<bool, string> =
            try
                this.Transact(fun transaction ->
                    let owner, position, cancelled =
                        query
                            transaction
                            "SELECT session_id, position, cancelled FROM calls WHERE id = @id;"
                            [ "@id", box (CallId.toText callId) ]
                            (fun reader ->
                                (SessionId.tryParse (reader.GetString 0)
                                 |> Result.mapError _.Message
                                 |> Stored.corruptOnError),
                                reader.GetInt64 1,
                                CallCancellation.ofCode (reader.GetInt64 2) <> CallCancellation.Active)
                        |> List.tryHead
                        |> Option.defaultWith (fun () -> invalidOp "Call owner is unavailable: Call not found.")

                    let controls = dispatchControlsIn transaction owner
                    controls.ended || cancelled || position < controls.cancelPosition)
            with failure ->
                Error failure.Message

        member this.Call(id) =
            this.Transact(fun transaction -> callIn transaction id |> fst)

        member this.Conversation(session, _limits) =
            this.Transact(fun transaction -> SessionContext.read transaction session)

        member this.BudgetUsage(session) =
            this.Transact(fun transaction -> budgetUsageIn transaction session)

        member this.PendingQuestions(session) =
            this.Transact(fun transaction -> pendingQuestionsIn transaction session)

        /// Bounded diagnostics use dispatch-time estimates, never today's reconstructed conversation.
        member this.ModelDiagnostics(session, selected: CallId option) =
            this.Transact(fun transaction ->
                let rows =
                    query
                        transaction
                        "SELECT c.id, c.position, c.state, a.payload, json_extract(a.metadata, '$.request_diagnostics'), json_extract(a.metadata, '$.compaction_result') FROM calls c JOIN observations a ON a.id = c.id WHERE c.session_id = @session AND c.kind = 'model' AND (@selected IS NULL OR c.position <= (SELECT position FROM calls WHERE id = @selected AND session_id = @session)) ORDER BY c.position DESC LIMIT 2;"
                        [ "@session", box (SessionId.toText session)
                          "@selected", selected |> Option.map CallId.toText |> Database.optionalText ]
                        (fun reader ->
                            reader.GetString 0,
                            reader.GetInt64 1,
                            reader.GetString 2,
                            (if reader.IsDBNull 3 then
                                 None
                             else
                                 Some(Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 3))),
                            (if reader.IsDBNull 4 then None else Some(reader.GetString 4)),
                            (if reader.IsDBNull 5 then None else Some(reader.GetString 5)))

                match rows with
                | [] -> Dispatch.reject "Model request diagnostics are unavailable for this Session."
                | (identity, position, state, observation, details, compactionResult) :: rest ->
                    if selected |> Option.exists (fun id -> CallId.toText id <> identity) then
                        Dispatch.reject "The selected record is not a model request in this Session."

                    let request = observation |> Option.bind _.request

                    let previous =
                        rest
                        |> List.tryHead
                        |> Option.bind (fun (_, _, _, value, _, _) -> value |> Option.bind _.request)

                    let tools value =
                        value
                        |> Option.map (fun request ->
                            request.tools
                            |> List.map (fun tool -> tool.name, tool.contractKey)
                            |> Map.ofList)
                        |> Option.defaultValue Map.empty

                    let before, after = tools previous, tools request
                    let comparable = previous.IsSome && request.IsSome

                    let changed =
                        Set.union (before |> Map.keys |> Set.ofSeq) (after |> Map.keys |> Set.ofSeq)
                        |> Set.filter (fun name -> comparable && before.TryFind name <> after.TryFind name)
                        |> Set.toList

                    let controls = controlsIn transaction session

                    let purpose, cut =
                        match request |> Option.map _.purpose with
                        | Some(ModelPurpose.Compact cut) -> "compact", Some cut.position
                        | Some ModelPurpose.Respond -> "respond", None
                        | None -> "unavailable", None

                    let parsed =
                        details
                        |> Option.map (fun text ->
                            use doc = System.Text.Json.JsonDocument.Parse text in doc.RootElement.Clone())

                    let compaction =
                        request
                        |> Option.bind (fun value ->
                            match value.purpose with
                            | ModelPurpose.Respond -> None
                            | ModelPurpose.Compact plan ->
                                Some
                                    {| estimated_input_tokens_before = plan.originalTokens
                                       estimated_input_tokens_target = plan.targetTokens
                                       estimated_input_tokens_limit = plan.maxInputTokens
                                       required_input_tokens = plan.requiredTokens
                                       covered_items = plan.itemCount
                                       result =
                                        compactionResult
                                        |> Option.map (fun text ->
                                            use doc = System.Text.Json.JsonDocument.Parse text
                                            doc.RootElement.Clone()) |})

                    let elapsed =
                        observation
                        |> Option.bind (fun value ->
                            Option.map2
                                (fun (Instant started) (Instant finished) -> max 0L (finished - started))
                                value.startedAt
                                value.completedAt)

                    {| session_id = SessionId.toText session
                       call_id = identity
                       position = position
                       state = state
                       purpose = purpose
                       compact_through = cut
                       compaction = compaction
                       elapsed_ms = elapsed
                       dispatch_estimate = parsed
                       usage = observation |> Option.map _.usage
                       request_available = request.IsSome
                       exact_request_available = false
                       prefix_digest = request |> Option.map _.prefixDigest
                       previous_call_id = rest |> List.tryHead |> Option.map (fun (id, _, _, _, _, _) -> id)
                       prefix_changed =
                        Option.map2
                            (fun (a: ModelRequestRecord) (b: ModelRequestRecord) -> a.prefixDigest <> b.prefixDigest)
                            previous
                            request
                       tool_comparison_available = comparable
                       changed_tools = List.truncate 32 changed
                       changed_tools_more = changed.Length > 32
                       included_inputs =
                        request
                        |> Option.map (fun value -> value.inputs |> List.truncate 32 |> List.map EntryId.toText)
                        |> Option.defaultValue []
                       included_inputs_more = request |> Option.exists (fun value -> value.inputs.Length > 32)
                       current_controls =
                        {| paused = controls.paused
                           stopped = controls.stopped
                           budget_paused = controls.budgetPaused
                           compact_requested = controls.compactRequested |}
                       note =
                        "Estimates use the named heuristic. Missing dispatch data is unavailable, not zero. This view does not reconstruct the historical serialized request." |})

        member this.Observations() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM observations WHERE payload IS NOT NULL ORDER BY position;"
                    []
                    (fun reader -> Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0)))

        member this.Calls() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE payload IS NOT NULL ORDER BY position;"
                    []
                    (fun reader ->
                        Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                        (CallState.parse (reader.GetString 1) |> Stored.corruptOnError)))

        member this.ActiveCalls(?session: SessionId) =
            this.Transact(fun transaction ->
                query
                    transaction
                    ("SELECT payload, state FROM calls WHERE state <> 'settled'"
                     + (if session.IsSome then " AND session_id = @session" else "")
                     + " ORDER BY position;")
                    (session
                     |> Option.map (fun id -> [ "@session", box (SessionId.toText id) ])
                     |> Option.defaultValue [])
                    (fun reader ->
                        Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                        (CallState.parse (reader.GetString 1) |> Stored.corruptOnError)))

        member this.CallState(id) =
            this.Transact(fun transaction -> callIn transaction id |> snd)
