namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

/// The selected, uncompressed conversation. Rows reference facts; they never own execution.
module internal ConversationPath =
    let private key session =
        [ "@session", box (SessionId.toText session) ]

    /// Capture inputs at dispatch, including failed requests. Retries do not duplicate those inputs.
    let beginRequest transaction (request: TurnRequest) =
        let inputs = SessionContext.orderedInputs transaction request.session request.inputs

        let results, rest =
            inputs
            |> List.partition (fun input ->
                match input.kind with
                | InputKind.ToolResult _ -> true
                | _ -> false)

        results |> List.iter (appendHistoryInput transaction request.session)

        let active =
            scalar transaction "SELECT active_turn FROM sessions WHERE id = @session;" (key request.session)

        let start = historyLength transaction request.session

        rest |> List.iter (appendHistoryInput transaction request.session)

        if active = box System.DBNull.Value then
            // Only the initial user input of a turn is independently editable.
            let initial =
                rest
                |> List.sortBy _.position
                |> List.tryFind (fun input -> input.source = InputSource.User && input.kind = InputKind.Message)
                |> Option.orElseWith (fun () -> rest |> List.tryHead)

            initial
            |> Option.iter (fun input ->
                execute
                    transaction
                    """
                    UPDATE conversation_items SET turn_start = COALESCE(turn_start, @ordinal)
                    WHERE path_id = (SELECT history_path FROM sessions WHERE id = @session) AND input_id = @input;
                    UPDATE sessions SET active_turn = @input WHERE id = @session;
                    """
                    [ "@session", box (SessionId.toText request.session)
                      "@input", box (EntryId.toText input.id)
                      "@ordinal", box start ]
                |> ignore)

    let appendResponse transaction session (observation: CallObservation) (indices: int list) =
        let start = historyLength transaction session

        indices
        |> List.iteri (fun offset index ->
            execute
                transaction
                """
                INSERT INTO conversation_items(path_id, ordinal, observation_id, item_index)
                SELECT history_path, @ordinal, @observation, @index FROM sessions WHERE id = @session;
                """
                [ "@session", box (SessionId.toText session)
                  "@ordinal", box (start + int64 offset)
                  "@observation", box (CallId.toText observation.id)
                  "@index", box index ]
            |> ignore)

    let finishIfIdle transaction session =
        execute
            transaction
            """
            UPDATE sessions SET active_turn = NULL WHERE id = @session
            AND NOT EXISTS(SELECT 1 FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1)
            AND NOT EXISTS(SELECT 1 FROM calls WHERE session_id = @session AND cancelled = 0
                           AND (state IN ('admitted', 'running') OR (state = 'blocked' AND initial_result = 0)))
            AND NOT EXISTS(SELECT 1 FROM goals WHERE session_id = @session AND state = 'active');
            """
            (key session)
        |> ignore

    let boundary transaction session beforeInput =
        match beforeInput with
        | None -> historyLength transaction session
        | Some input ->
            query
                transaction
                (selectedHistorySql
                 + $"""
                SELECT t.turn_start FROM session_history t JOIN entries i ON i.id = t.input_id
                WHERE t.session_id = @session AND t.input_id = @input AND t.turn_start IS NOT NULL AND i.kind = 'message'
                  AND json_extract(i.metadata, '%s{StorePath.Entry.source}') = 'user';
                """)
                [ "@session", box (SessionId.toText session)
                  "@input", box (EntryId.toText input) ]
                (fun reader -> reader.GetInt64 0)
            |> List.tryHead
            |> Option.defaultWith (fun () ->
                Dispatch.reject "Select the initial user message of a retained conversation turn.")

    /// Install a prefix into a fresh or rewound Session. The caller owns cancellation and controls.
    let select transaction source target count position =
        let selected = SessionContext.selectPrefix transaction source count

        // Both rewind and fork create a successor. Existing paths and their prefixes stay intact.
        execute
            transaction
            """
            INSERT INTO conversation_paths(parent_id, parent_count)
            SELECT CASE WHEN @count = 0 THEN NULL ELSE history_path END, @count FROM sessions WHERE id = @source;
            UPDATE sessions SET history_path = last_insert_rowid(), active_turn = NULL,
                                presentation_epoch = NULL, path_position = @position WHERE id = @target;
            """
            [ "@source", box (SessionId.toText source)
              "@target", box (SessionId.toText target)
              "@count", box count
              "@position", box position ]
        |> ignore

        SessionContext.replace transaction target position selected

    let notice transaction limits session (position: int64) =
        let input =
            { id =
                EntryId.derive [ "conversation-path"; SessionId.toText session; string (position: int64) ]
                |> Result.mapError _.Message
                |> Stored.corruptOnError
              session = session
              position = nextPosition transaction
              source = InputSource.Runtime "conversation"
              kind = InputKind.Notice
              content =
                content
                    limits
                    "Conversation history was selected again. No previous Goal authorizes continuation. Files and external resources retain their current state; inspect them when needed." }

        StoreRecords.appendInput transaction input "conversation-path"
