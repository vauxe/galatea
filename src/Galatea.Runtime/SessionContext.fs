namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

/// Current context references retained history; it does not copy conversation bodies.
module internal SessionContext =
    type Reference =
        | Input of EntryId
        | Response of CallId * int

    let private readReference (reader: Microsoft.Data.Sqlite.SqliteDataReader) =
        if not (reader.IsDBNull 0) then
            Input(
                EntryId.tryParse (reader.GetString 0)
                |> Result.mapError _.Message
                |> Stored.corruptOnError
            )
        else
            Response(
                CallId.tryParse (reader.GetString 1)
                |> Result.mapError _.Message
                |> Stored.corruptOnError,
                reader.GetInt32 2
            )

    let private references transaction session =
        query
            transaction
            "SELECT input_id, observation_id, item_index FROM session_context WHERE session_id = @session ORDER BY ordinal;"
            [ "@session", box (SessionId.toText session) ]
            readReference

    let readInputs transaction session ids =
        query
            transaction
            (selectedHistorySql
             + "SELECT requested.value, i.payload FROM json_each(@ids) requested LEFT JOIN entries i ON i.id = requested.value AND (i.session_id = @session OR EXISTS(SELECT 1 FROM session_history h WHERE h.session_id = @session AND h.input_id = i.id) OR EXISTS(SELECT 1 FROM session_context x WHERE x.session_id = @session AND x.input_id = i.id)) ORDER BY requested.key;")
            [ "@ids", box (ids |> List.map EntryId.toText |> Serialization.encode |> Utf8.decode)
              "@session", box (SessionId.toText session) ]
            (fun reader ->
                if reader.IsDBNull 1 then
                    Dispatch.reject "Current context references missing or unavailable input."

                let input = Serialization.decode<Input> (reader.GetFieldValue<byte[]> 1)

                if EntryId.toText input.id <> reader.GetString 0 then
                    invalidOp "Stored input identity does not match its context reference."

                input)

    let private response (observation: CallObservation) =
        match observation.outcome with
        | Some(CallOutcome.Returned(InvocationOutput.Model value)) -> value
        | _ -> Dispatch.reject "Current context response is unavailable."

    let private envelopeRows transaction session =
        query
            transaction
            "SELECT observation_id, start_index, predecessors_removed FROM context_envelopes WHERE session_id = @session ORDER BY start_index, observation_id;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader ->
                CallId.tryParse (reader.GetString 0)
                |> Result.mapError _.Message
                |> Stored.corruptOnError,
                reader.GetInt32 1,
                reader.GetInt64 2 <> 0L)

    let read transaction session =
        let retained = references transaction session
        let native = envelopeRows transaction session

        let inputs =
            retained
            |> List.choose (function
                | Input id -> Some id
                | _ -> None)
            |> readInputs transaction session
            |> List.map (fun input -> input.id, input)
            |> Map.ofList

        let responses =
            query
                transaction
                "SELECT payload FROM observations WHERE id IN (SELECT observation_id FROM session_context WHERE session_id = @session UNION SELECT observation_id FROM context_envelopes WHERE session_id = @session);"
                [ "@session", box (SessionId.toText session) ]
                (fun reader ->
                    if reader.IsDBNull 0 then
                        Dispatch.reject "Current context response is unavailable."

                    let value = Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0)
                    let output = response value
                    value.id, (List.toArray output.items, output.envelope))
            |> Map.ofList

        let output id =
            responses.TryFind id
            |> Option.defaultWith (fun () -> Dispatch.reject "Current context response is missing.")

        let history =
            retained
            |> List.map (function
                | Input id -> Transcript.input inputs[id]
                | Response(id, index) ->
                    match output id |> fst |> Array.tryItem index with
                    | Some(ModelItem.Text body) -> TranscriptItem.AssistantText body
                    | Some(ModelItem.ToolCall call) -> TranscriptItem.ToolCall call
                    | _ -> Dispatch.reject "Current context response item is unavailable.")

        let envelopes =
            native
            |> List.map (fun (id, start, removed) ->
                let original =
                    output id
                    |> snd
                    |> Option.defaultWith (fun () -> Dispatch.reject "Current native envelope is unavailable.")

                { original with
                    startIndex = start
                    predecessorsRemoved = removed })

        history, envelopes

    // The startup position is the first position allocated under this store owner.
    let anchorIn transaction startupPosition session : ContextAnchor option =
        // Model calls run one at a time per Session, so call order also gives completion order.
        // Check the purpose after selecting the latest commit so compaction invalidates the anchor.
        let latest =
            query transaction """
                SELECT id, payload FROM (
                    SELECT a.id, a.purpose, a.payload
                    FROM observations a
                    JOIN calls c ON c.id = a.id
                    JOIN sessions s ON s.id = c.session_id
                    WHERE c.session_id = @session AND c.position > s.path_position
                      AND c.position >= @startup
                      AND a.context_committed = 1 AND a.completed = 1
                    ORDER BY c.position DESC LIMIT 1
                )
                WHERE purpose = 'respond' AND payload IS NOT NULL;
                """ [ "@session", box (SessionId.toText session); "@startup", box startupPosition ] (fun reader ->
                reader.GetString 0, Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 1))
            |> List.tryHead

        match latest with
        | Some(observationId, observation) ->
            match observation.request, observation.usage.inputTokens with
            | Some record, Some inputTokens when inputTokens > 0L ->
                let covered =
                    scalar
                        transaction
                        """
                        SELECT COUNT(*) - COALESCE(SUM(CASE WHEN observation_id = @id THEN 1 ELSE 0 END), 0)
                        FROM session_context WHERE session_id = @session;
                        """
                        [ "@session", box (SessionId.toText session); "@id", box observationId ]
                    |> unbox<int64>
                    |> int

                Some
                    { prefix = record.prefix
                      prefixDigest = record.prefixDigest
                      model = record.binding.model
                      dialect = record.binding.dialect
                      imageDetailPolicy = record.imageDetailPolicy
                      tools = record.tools
                      coveredItems = covered
                      inputTokens = inputTokens }
            | _ -> None
        | None -> None

    let orderedInputs transaction session ids =
        readInputs transaction session ids |> Transcript.orderedInputs

    let userMessageIndices transaction session count =
        query
            transaction
            $"SELECT x.ordinal FROM session_context x JOIN entries i ON i.id = x.input_id WHERE x.session_id = @session AND x.ordinal < @count AND i.kind = 'message' AND json_extract(i.metadata, '%s{StorePath.Entry.source}') = 'user' ORDER BY x.ordinal;"
            [ "@session", box (SessionId.toText session); "@count", box count ]
            (fun reader -> reader.GetInt32 0)

    let compose transaction (record: ModelRequestRecord) =
        let history, envelopes = read transaction record.session

        match record.purpose with
        | ModelPurpose.Respond ->
            let inputs = readInputs transaction record.session record.inputs
            ModelRequestRecord.compose record (Transcript.appendInputs history inputs) envelopes
        | ModelPurpose.Compact cut ->
            if cut.itemCount < 1 || cut.itemCount > history.Length then
                Dispatch.reject "Compaction boundary is no longer available."

            ModelRequestRecord.compose record (history |> List.take cut.itemCount) []

    let validateRequest transaction (request: TurnRequest) =
        let expected = compose transaction (ModelRequestRecord.ofRequest request)

        if
            request.conversation <> expected.conversation
            || request.envelopes <> expected.envelopes
        then
            raise (DispatchException DispatchError.StaleRequest)

    let private insert transaction session ordinal reference =
        let input, observation, index =
            match reference with
            | Input id -> box (EntryId.toText id), box System.DBNull.Value, box System.DBNull.Value
            | Response(id, index) -> box System.DBNull.Value, box (CallId.toText id), box index

        execute
            transaction
            "INSERT INTO session_context(session_id, ordinal, input_id, observation_id, item_index) VALUES (@session, @ordinal, @input, @observation, @index);"
            [ "@session", box (SessionId.toText session)
              "@ordinal", box ordinal
              "@input", input
              "@observation", observation
              "@index", index ]
        |> ignore

    let append transaction session (observation: CallObservation) inputs (output: TurnResponse) indices =
        let existing =
            scalar
                transaction
                "SELECT COUNT(*) FROM session_context WHERE session_id = @session;"
                [ "@session", box (SessionId.toText session) ]
            |> unbox<int64>
            |> int

        let added =
            [ yield!
                  orderedInputs transaction session inputs
                  |> List.map (fun input -> Input input.id)
              for index in indices do
                  yield Response(observation.id, index) ]

        added
        |> List.iteri (fun index reference -> insert transaction session (existing + index) reference)

        output.envelope
        |> Option.iter (fun envelope ->
            execute
                transaction
                "INSERT INTO context_envelopes(session_id, observation_id, start_index, predecessors_removed) VALUES (@session, @observation, @start, @removed);"
                [ "@session", box (SessionId.toText session)
                  "@observation", box (CallId.toText observation.id)
                  "@start", box envelope.startIndex
                  "@removed", box envelope.predecessorsRemoved ]
            |> ignore)

    let retainedEnvelopes count length replacementCount (envelopes: NativeEnvelope list) =
        envelopes
        |> List.choose (fun envelope ->
            if
                envelope.startIndex >= count
                && envelope.startIndex <= length
                && envelope.itemCount > 0
                && envelope.itemCount <= length - envelope.startIndex
            then
                Some
                    { envelope with
                        startIndex = envelope.startIndex - count + replacementCount
                        predecessorsRemoved = count > 0 || envelope.predecessorsRemoved }
            else
                None)

    let compact transaction session (cut: CompactionCut) retainedUserItems (summary: Input) =
        let prior = references transaction session
        let preserved = retainedUserItems |> List.map (fun index -> prior[index])
        let retained = preserved @ (prior |> List.skip cut.itemCount)
        let key = [ "@session", box (SessionId.toText session) ]

        execute transaction "DELETE FROM session_context WHERE session_id = @session;" key
        |> ignore

        insert transaction session 0 (Input summary.id)

        retained
        |> List.iteri (fun index reference -> insert transaction session (index + 1) reference)

        for id, start, removed in envelopeRows transaction session do
            let original =
                (observationIn transaction id |> response).envelope
                |> Option.defaultWith (fun () -> Dispatch.reject "Current native envelope is unavailable.")

            let retained =
                retainedEnvelopes
                    cut.itemCount
                    prior.Length
                    (1 + preserved.Length)
                    [ { original with
                          startIndex = start
                          predecessorsRemoved = removed } ]

            match retained with
            | [ envelope ] ->
                execute
                    transaction
                    "UPDATE context_envelopes SET start_index = @start, predecessors_removed = @removed WHERE session_id = @session AND observation_id = @id;"
                    [ "@session", box (SessionId.toText session)
                      "@start", box envelope.startIndex
                      "@removed", box envelope.predecessorsRemoved
                      "@id", box (CallId.toText id) ]
                |> ignore
            | _ ->
                execute
                    transaction
                    "DELETE FROM context_envelopes WHERE session_id = @session AND observation_id = @id;"
                    [ "@session", box (SessionId.toText session); "@id", box (CallId.toText id) ]
                |> ignore

        // Rebuild current boundaries without rewriting original history.
        let retainedCuts =
            query
                transaction
                "SELECT position, item_count FROM context_cuts WHERE session_id = @session AND item_count > @cut;"
                [ "@session", box (SessionId.toText session); "@cut", box cut.itemCount ]
                (fun reader -> reader.GetInt64 0, reader.GetInt32 1)

        execute
            transaction
            "DELETE FROM context_cuts WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

        for position, count in retainedCuts do
            execute
                transaction
                "INSERT INTO context_cuts(session_id, position, item_count) VALUES (@session, @position, @count);"
                [ "@session", box (SessionId.toText session)
                  "@position", box position
                  "@count", box (count - cut.itemCount + 1 + retainedUserItems.Length) ]
            |> ignore

    /// Reuse only summaries whose complete coverage lies inside the selected path prefix.
    let selectPrefix transaction source count =
        let summary =
            query transaction $"""
                SELECT i.id, json_extract(i.metadata, '%s{StorePath.Entry.historyCount}') FROM session_context x JOIN entries i ON i.id = x.input_id
                WHERE x.session_id = @session AND x.ordinal = 0 AND i.kind = 'summary'
                  AND i.payload IS NOT NULL AND json_extract(i.metadata, '%s{StorePath.Entry.historyCount}') <= @count;
                """ [ "@session", box (SessionId.toText source); "@count", box count ] (fun reader ->
                (EntryId.tryParse (reader.GetString 0)
                 |> Result.mapError _.Message
                 |> Stored.corruptOnError),
                reader.GetInt64 1)
            |> List.tryHead

        let covered = summary |> Option.map snd |> Option.defaultValue 0L

        let retained =
            match summary with
            | None -> []
            | Some(id, _) ->
                Input id
                :: query
                    transaction
                    (selectedHistorySql
                     + """
                    SELECT x.input_id, x.observation_id, x.item_index FROM session_context x JOIN session_history h
                    ON h.session_id = x.session_id AND h.input_id = x.input_id
                    WHERE x.session_id = @session AND h.ordinal < @covered ORDER BY x.ordinal;
                    """)
                    [ "@session", box (SessionId.toText source); "@covered", box covered ]
                    readReference

        retained
        @ query
            transaction
            (selectedHistorySql
             + """
            SELECT input_id, observation_id, item_index FROM session_history
            WHERE session_id = @session AND ordinal >= @covered AND ordinal < @count ORDER BY ordinal;
            """)
            [ "@session", box (SessionId.toText source)
              "@covered", box covered
              "@count", box count ]
            readReference


    /// Install a complete context and its native replay metadata in the caller's transaction.
    let replace transaction target position selected =
        execute
            transaction
            """
            DELETE FROM session_context WHERE session_id = @session;
            DELETE FROM context_envelopes WHERE session_id = @session;
            DELETE FROM context_cuts WHERE session_id = @session;
            """
            [ "@session", box (SessionId.toText target) ]
        |> ignore

        selected |> List.iteri (insert transaction target)

        let observations =
            query transaction """
                SELECT observation_id, MIN(ordinal), COUNT(*) FROM session_context
                WHERE session_id = @session AND observation_id IS NOT NULL GROUP BY observation_id;
                """ [ "@session", box (SessionId.toText target) ] (fun reader ->
                reader.GetString 0, reader.GetInt32 1, reader.GetInt32 2)

        for id, start, count in observations do
            let observation =
                CallId.tryParse id
                |> Result.mapError _.Message
                |> Stored.corruptOnError
                |> observationIn transaction

            let output = response observation

            output.envelope
            |> Option.iter (fun envelope ->
                if envelope.itemCount <> count then
                    Dispatch.reject "The retained native response is incomplete."

                execute
                    transaction
                    """
                    INSERT INTO context_envelopes(session_id, observation_id, start_index, predecessors_removed)
                    VALUES (@session, @observation, @start, 1);
                    """
                    [ "@session", box (SessionId.toText target)
                      "@observation", box id
                      "@start", box start ]
                |> ignore)

        let history, _ = read transaction target

        if not (Context.closed history) then
            Dispatch.reject "Select a completed turn boundary; the selected history has unmatched tool calls."

        if not history.IsEmpty then
            execute
                transaction
                "INSERT INTO context_cuts(session_id, position, item_count) VALUES (@session, @position, @count);"
                [ "@session", box (SessionId.toText target)
                  "@position", box position
                  "@count", box history.Length ]
            |> ignore
