namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

/// Current context references retained history; it does not copy conversation bodies.
module internal SessionContext =
    type private Reference =
        | Input of EntryId
        | Response of CallId * int

    let private references transaction session =
        query
            transaction
            "SELECT input_id, observation_id, item_index FROM session_context WHERE session_id = @session ORDER BY ordinal;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader ->
                if not (reader.IsDBNull 0) then
                    Input(
                        EntryId.tryParse (reader.GetString 0)
                        |> Result.mapError _.Message
                        |> Database.require
                    )
                else
                    Response(
                        CallId.tryParse (reader.GetString 1)
                        |> Result.mapError _.Message
                        |> Database.require,
                        reader.GetInt32 2
                    ))

    let readInputs transaction session ids =
        query
            transaction
            "SELECT requested.value, i.payload FROM json_each(@ids) requested LEFT JOIN entries i ON i.id = requested.value AND i.session_id = @session ORDER BY requested.key;"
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
                |> Database.require,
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

    let private orderedInputs transaction session ids =
        ids
        |> readInputs transaction session
        |> List.sortBy (fun input ->
            let rank =
                match input.kind with
                | InputKind.ToolResult _ -> 0
                | InputKind.Presentation -> 1
                | _ -> 2

            rank, input.position)

    let userMessageIndices transaction session count =
        query
            transaction
            "SELECT x.ordinal FROM session_context x JOIN entries i ON i.id = x.input_id WHERE x.session_id = @session AND x.ordinal < @count AND i.kind = 'message' AND json_extract(i.metadata, '$.source') = 'user' ORDER BY x.ordinal;"
            [ "@session", box (SessionId.toText session); "@count", box count ]
            (fun reader -> reader.GetInt32 0)

    let compose transaction (record: ModelRequestRecord) =
        let history, envelopes = read transaction record.session

        match record.purpose with
        | ModelPurpose.Respond ->
            let inputs = orderedInputs transaction record.session record.inputs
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

    let append transaction session (observation: CallObservation) inputs (output: TurnResponse) actions =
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
              for action in actions do
                  match action with
                  | ItemAdmission.Reply(index, _)
                  | ItemAdmission.Tool(index, _) -> yield Response(observation.id, index)
                  | ItemAdmission.RejectedTool(call, _) ->
                      let index =
                          output.items |> List.findIndex (fun item -> item = ModelItem.ToolCall call)

                      yield Response(observation.id, index)
                  | ItemAdmission.Diagnostic _ -> () ]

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
                    "UPDATE context_envelopes SET start_index = @start, predecessors_removed = @removed WHERE observation_id = @id;"
                    [ "@start", box envelope.startIndex
                      "@removed", box envelope.predecessorsRemoved
                      "@id", box (CallId.toText id) ]
                |> ignore
            | _ ->
                execute
                    transaction
                    "DELETE FROM context_envelopes WHERE observation_id = @id;"
                    [ "@id", box (CallId.toText id) ]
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
