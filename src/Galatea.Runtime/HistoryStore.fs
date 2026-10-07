namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<RequireQualifiedAccess>]
type ConversationPayload =
    | Input of Input
    | Call of Call * string
    | Attempt of Attempt
    | Unavailable

type ConversationRecord =
    { kind: string
      id: string
      position: int64
      recordedAt: int64
      call: Call option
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
    let private readRecord transaction (reader: Microsoft.Data.Sqlite.SqliteDataReader) =
        let kind = reader.GetString 0

        let payload =
            if reader.IsDBNull 4 then
                ConversationPayload.Unavailable
            else
                let bytes = reader.GetFieldValue<byte[]> 4

                match kind with
                | "input" -> ConversationPayload.Input(Serialization.decode<Input> bytes)
                | "call" -> ConversationPayload.Call(Serialization.decode<Call> bytes, reader.GetString 5)
                | _ -> ConversationPayload.Attempt(decodeAttempt transaction bytes)

        { kind = kind
          id = reader.GetString 1
          position = reader.GetInt64 2
          recordedAt = reader.GetInt64 3
          call =
            if reader.IsDBNull 6 then
                None
            else
                Some(Serialization.decode<Call> (reader.GetFieldValue<byte[]> 6))
          payload = payload }

    type Store with
        member this.ConversationRecord(session: SessionId, identity: string) =
            this.Transact(fun transaction ->
                if String.IsNullOrWhiteSpace identity || identity.Length > 256 then
                    Dispatch.reject "Conversation record identity is invalid."

                query
                    transaction
                    """
                    SELECT kind, id, position, recorded_at, payload, state, call_payload FROM (
                        SELECT 'input' AS kind, i.id, i.position, i.recorded_at, i.payload, '' AS state, NULL AS call_payload FROM inputs i WHERE i.session_id = @session
                        UNION ALL
                        SELECT 'call', c.id, c.position, c.recorded_at, c.payload, c.state, c.payload FROM calls c WHERE c.session_id = @session
                        UNION ALL
                        SELECT 'attempt', a.id, a.position, a.recorded_at, a.payload, '', c.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND a.completed = 1
                    ) WHERE id = @id LIMIT 1;
                    """
                    [ "@session", box (SessionId.toText session); "@id", box identity ]
                    (readRecord transaction)
                |> List.tryHead)

        member this.ConversationPage
            (
                session: SessionId,
                queryText: string option,
                anchor: string option,
                identity: string option,
                cursorText: string option,
                pageSize: int
            ) =
            this.Transact(fun transaction ->
                if pageSize < 1 || pageSize > 32 then
                    Dispatch.reject "Conversation page size must be between 1 and 32."

                if queryText |> Option.exists (fun value -> value.Length > 256) then
                    Dispatch.reject "Conversation search is too long."

                let filter =
                    Serialization.encode (session, queryText, anchor, identity)
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                let maximum =
                    scalar transaction "SELECT next_position - 1 FROM metadata WHERE id = 1;" []
                    |> unbox<int64>

                let parsed =
                    cursorText
                    |> Option.map (fun value ->
                        let cursor = Serialization.decodeCursor<ConversationCursor> "Conversation" value

                        if
                            cursor.filter <> filter
                            || cursor.snapshot < 0L
                            || cursor.snapshot > maximum
                            || cursor.before < 0L
                            || cursor.before > cursor.snapshot + 1L
                        then
                            Dispatch.reject "Conversation cursor does not match this query."

                        cursor)

                let snapshot = parsed |> Option.map _.snapshot |> Option.defaultValue maximum

                let before, anchorPosition =
                    match parsed, anchor with
                    | Some value, _ -> value.before, None
                    | None, None -> snapshot + 1L, None
                    | None, Some identity ->
                        let found =
                            query
                                transaction
                                "SELECT position FROM inputs WHERE id = @id AND session_id = @session UNION ALL SELECT position FROM calls WHERE id = @id AND session_id = @session UNION ALL SELECT a.position FROM attempts a JOIN calls c ON c.id = a.call_id WHERE a.id = @id AND c.session_id = @session;"
                                [ "@id", box identity; "@session", box (SessionId.toText session) ]
                                (fun reader -> reader.GetInt64 0)
                            |> List.tryHead
                            |> Option.defaultWith (fun () -> Dispatch.reject "Conversation anchor is unavailable.")

                        let newer =
                            query
                                transaction
                                """
                                WITH records AS (
                                    SELECT position FROM inputs WHERE session_id = @session
                                    UNION ALL SELECT position FROM calls WHERE session_id = @session
                                    UNION ALL SELECT a.position FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND a.completed = 1
                                )
                                SELECT position FROM records WHERE position > @anchor AND position <= @snapshot ORDER BY position LIMIT @limit;
                                """
                                [ "@session", box (SessionId.toText session)
                                  "@anchor", box found
                                  "@snapshot", box snapshot
                                  "@limit", box (pageSize / 2) ]
                                (fun reader -> reader.GetInt64 0)

                        newer
                        |> List.tryLast
                        |> Option.defaultValue found
                        |> fun position -> position + 1L, Some found

                let sql =
                    """
                    WITH records AS (
                        SELECT 'input' AS kind, i.id, i.position, i.recorded_at, i.payload, '' AS state, NULL AS owner, NULL AS call_payload FROM inputs i WHERE i.session_id = @session
                        UNION ALL
                        SELECT 'call', c.id, c.position, c.recorded_at, c.payload, c.state, c.parent_id, c.payload FROM calls c WHERE c.session_id = @session AND (c.kind <> 'reply' OR @id IS NOT NULL)
                        UNION ALL
                        SELECT 'attempt', a.id, a.position, a.recorded_at, a.payload, '', a.call_id, c.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND a.completed = 1
                    )
                    SELECT kind, id, position, recorded_at, payload, state, call_payload FROM records
                    WHERE position < @before AND position <= @snapshot
                      AND (@id IS NULL OR id = @id OR owner = @id)
                    ORDER BY position DESC LIMIT @limit;
                    """

                let readPage before =
                    query
                        transaction
                        sql
                        [ "@session", box (SessionId.toText session)
                          "@before", box before
                          "@snapshot", box snapshot
                          "@id", Database.optionalText identity
                          "@limit", box (if queryText.IsSome then 128 else pageSize + 1) ]
                        (readRecord transaction)

                let entries =
                    match queryText with
                    | None -> readPage before
                    | Some text ->
                        let found = ResizeArray<ConversationRecord>()
                        let mutable before = before
                        let mutable more = true

                        while more && found.Count <= pageSize do
                            let batch = readPage before

                            for entry in batch do
                                let bytes =
                                    match entry.payload with
                                    | ConversationPayload.Input value -> Some(Serialization.encode value)
                                    | ConversationPayload.Call(value, _) -> Some(Serialization.encode value)
                                    | ConversationPayload.Attempt value -> Some(Serialization.encode value)
                                    | ConversationPayload.Unavailable -> None

                                if
                                    bytes
                                    |> Option.exists (fun bytes ->
                                        (Utf8.decode bytes).Contains(text, StringComparison.Ordinal))
                                then
                                    found.Add entry

                            more <- batch.Length = 128
                            batch |> List.tryLast |> Option.iter (fun entry -> before <- entry.position)

                        List.ofSeq found

                let page = entries |> List.truncate pageSize

                let continuation =
                    if entries.Length > pageSize then
                        page
                        |> List.last
                        |> fun last ->
                            { filter = filter
                              snapshot = snapshot
                              before = last.position }
                            |> Serialization.encode
                            |> Convert.ToBase64String
                            |> Some
                    else
                        None

                ConversationPage(
                    { filter = filter
                      snapshot = snapshot
                      before = before },
                    anchorPosition,
                    page,
                    continuation
                ))

        member this.ToolSelection(session: SessionId) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT contract_keys FROM tool_selections WHERE session_id = @session ORDER BY position DESC LIMIT 1;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader -> Serialization.decode<string list> (reader.GetFieldValue<byte[]> 0))
                |> List.tryHead)

        member this.SelectTools(callId: CallId, contractKeys: string list) =
            this.Transact(fun transaction ->
                let call, _ = callIn transaction callId

                let prior =
                    query
                        transaction
                        "SELECT contract_keys FROM tool_selections WHERE call_id = @call;"
                        [ "@call", box (CallId.toText callId) ]
                        (fun reader -> Serialization.decode<string list> (reader.GetFieldValue<byte[]> 0))
                    |> List.tryHead

                match prior with
                | Some keys when keys <> contractKeys ->
                    Dispatch.reject "This Call already recorded another tool selection."
                | Some _ -> ()
                | None ->
                    execute
                        transaction
                        "INSERT INTO tool_selections(call_id, session_id, position, contract_keys) VALUES (@call, @session, @position, @keys);"
                        [ "@call", box (CallId.toText callId)
                          "@session", box (SessionId.toText call.session)
                          "@position", box (nextPosition transaction)
                          "@keys", box (Serialization.encode contractKeys) ]
                    |> ignore)

        member this.CallCancelled(id) =
            this.Transact(fun transaction -> callIn transaction id |> fst |> callCancelled transaction)

        member this.Call(id) =
            this.Transact(fun transaction -> callIn transaction id |> fst)

        member this.HasReturnedAttempt(call: CallId) =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT COUNT(*) FROM attempts WHERE call_id = @call AND completed = 1 AND json_extract(metadata, '$.outcome') = 'returned';"
                    [ "@call", box (CallId.toText call) ]
                |> unbox<int64> > 0L)

        member this.Conversation(session, limits) =
            this.Transact(fun transaction ->
                let latest =
                    query
                        transaction
                        "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND c.kind = 'model' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
                        [ "@session", box (SessionId.toText session) ]
                        (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
                    |> List.tryFind (fun attempt -> attempt.request.IsSome)

                match latest with
                | Some { request = Some { purpose = ModelPurpose.Compact cut }
                         call = call } ->
                    let summary =
                        query
                            transaction
                            "SELECT payload FROM inputs WHERE consumed_by = @call ORDER BY position DESC LIMIT 1;"
                            [ "@call", box (CallId.toText call) ]
                            (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                        |> List.tryHead
                        |> Option.defaultWith (fun () -> Dispatch.reject "Compaction summary is missing.")

                    Transcript.input summary :: cut.retained, cut.retainedEnvelopes
                | Some({ request = Some request
                         outcome = Some(CallOutcome.Returned(AttemptOutput.Model response)) } as attempt) ->
                    let controls = dispatchControlsIn transaction session
                    let call, _ = callIn transaction attempt.call

                    let response =
                        if
                            call.position < controls.cancelPosition
                            && attempt.position > controls.cancelPosition
                        then
                            { response with
                                items = []
                                envelope = None }
                        else
                            response

                    let history =
                        request.conversation
                        @ (Admission.items limits request.tools response |> Transcript.response)

                    let envelopes = request.envelopes @ (response.envelope |> Option.toList)
                    history, envelopes
                | Some { request = Some request } -> request.conversation, request.envelopes
                | _ -> [], [])

        member this.BudgetUsage(session) =
            this.Transact(fun transaction -> budgetUsageIn transaction session)

        member this.Resources(session) =
            this.Transact(fun transaction ->
                let charged = budgetUsageIn transaction session

                let capacity sql limit =
                    let used = scalar transaction sql [] |> unbox<int64>

                    {| used = used
                       limit = limit
                       available = max 0L (int64 limit - used) |}

                {| tokens_charged = charged
                   balance =
                    (dispatchControlsIn transaction session).budget
                    |> Option.map (fun budget -> max 0L (budget - charged))
                   capacity =
                    {| calls =
                        capacity
                            "SELECT COUNT(*) FROM calls WHERE state = 'running';"
                            transaction.limits.maxRunningCalls
                       provider_turns =
                        capacity
                            "SELECT COUNT(*) FROM calls WHERE kind = 'model' AND state = 'running';"
                            transaction.limits.maxProviderTurns
                       subagents =
                        capacity
                            "SELECT COUNT(*) FROM sessions WHERE root_id <> id AND ended = 0;"
                            transaction.limits.maxSubagents |} |})

        member this.Attempts() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM attempts WHERE payload IS NOT NULL ORDER BY position;"
                    []
                    (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0)))

        member this.Calls() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE payload IS NOT NULL ORDER BY position;"
                    []
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1))

        member this.OriginAttempt(parent) =
            this.Transact(fun transaction ->
                match parent with
                | None -> None
                | Some id ->
                    query
                        transaction
                        "SELECT id FROM attempts WHERE call_id = @id AND completed = 1 ORDER BY position DESC LIMIT 1;"
                        [ "@id", box (CallId.toText id) ]
                        (fun reader -> AttemptId.tryParse (reader.GetString 0) |> Database.require)
                    |> List.tryHead)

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
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1))

        member this.CallState(id) =
            this.Transact(fun transaction -> callIn transaction id |> snd)
