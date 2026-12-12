namespace Galatea.Agent

open System.IO
open Galatea.Core
open StoreSql

/// Run state lives on the original client input. Reading it never follows the current branch.
module internal StoreRuns =
    let bindingIssue tx (SessionId id) =
        if hasRow tx "SELECT 1 FROM sessions WHERE id=@id AND needs_binding=1" [ "@id", box id ] then
            Some $"Restored Session {id} needs a provider. Bind it explicitly and select a new workspace if needed."
        else
            None

    // Count durable work at its owner. The writer checks the whole fan-out before inserting any row.
    let private sessionLimit = 64
    let private storeLimit = 4096

    let capacity tx (destinations: SessionId list) : Result<unit, string> =
        let fits destination count limit =
            let filter field =
                match destination with
                | None -> ""
                | Some _ -> " AND " + field + "=@session"

            let sid = filter "session_id"
            let parent = filter "s.parent_id"
            let target = filter "report_to"

            let args =
                match destination with
                | Some(SessionId id) -> [ "@session", box id ]
                | None -> []

            not (
                hasRow
                    tx
                    $"SELECT 1 FROM (
                    SELECT 1 FROM messages WHERE queued=1%s{sid}
                    UNION ALL SELECT 1 FROM messages WHERE run_state IN ('active','private')%s{sid}
                    UNION ALL SELECT 1 FROM group_wakes WHERE 1=1%s{sid}
                    UNION ALL SELECT 1 FROM messages WHERE report_to IS NOT NULL%s{target}
                    UNION ALL SELECT 1 FROM tasks WHERE done=0 AND report_reserved=1%s{sid}
                    UNION ALL SELECT 1 FROM tasks t JOIN sessions s ON t.session_id=s.id
                        WHERE t.done=0 AND t.report_reserved=1 AND s.parent_id IS NOT NULL%s{parent}
                  ) LIMIT 1 OFFSET @offset"
                    (("@offset", box (limit - count)) :: args)
            )

        let total = destinations.Length

        if destinations.IsEmpty then
            Ok()
        elif total > storeLimit then
            Error "The dispatch has too many recipients."
        elif
            destinations
            |> List.countBy id
            |> List.exists (fun (session, n) -> n > sessionLimit || not (fits (Some session) n sessionLimit))
        then
            Error "Too many queued inputs for this Session. Wait for an existing run to finish."
        elif not (fits None total storeLimit) then
            Error "Too many queued inputs across Sessions. Wait for an existing run to finish."
        else
            match List.tryPick (bindingIssue tx) destinations with
            | Some reason -> Error reason
            | None -> Ok()

    let finishPrivate tx (SessionId id) =
        execute
            tx
            "UPDATE messages SET run_state=NULL WHERE session_id=@session AND run_state='private'"
            [ "@session", box id ]
        |> ignore

    let identity tx =
        query tx "SELECT id FROM store_identity WHERE singleton=1" [] (fun r -> r.GetString 0)
        |> List.exactlyOne

    let lookup tx key : RunSnapshot option =
        let field, retiredField, value =
            match key with
            | RunKey.Command command -> "client_id", "id", command
            | RunKey.Input input -> "id", "input_id", input

        // A fork owns only the answer. After source deletion use the earliest surviving copy.
        query
            tx
            $"SELECT (SELECT id FROM store_identity), client_id, id, session_id, run_state, answer_id, attempts
              FROM messages WHERE %s{field}=@key AND client_id IS NOT NULL AND run_state IS NOT NULL
              UNION ALL
              SELECT (SELECT id FROM store_identity), r.id, r.input_id, m.session_id, 'answered', m.id, r.attempts
              FROM retired_commands r JOIN messages m ON m.seq=(
                  SELECT seq FROM messages WHERE origin_id=r.input_id AND kind='assistant' ORDER BY seq LIMIT 1)
              WHERE r.%s{retiredField}=@key LIMIT 1"
            [ "@key", box value ]
            (fun row ->
                let status =
                    match row.GetString 4 with
                    | "queued" -> RunStatus.Queued
                    | "held" -> RunStatus.Held
                    | "active" -> RunStatus.Active
                    | "answered" -> RunStatus.Answered(row.GetString 5)
                    | "failed" -> RunStatus.Failed
                    | "cancelled" -> RunStatus.Cancelled
                    | "interrupted" -> RunStatus.Interrupted
                    | other -> raise (InvalidDataException $"Invalid run state '{other}'.")

                {
                    storeId = row.GetString 0
                    commandId = row.GetString 1
                    inputId = row.GetString 2
                    sessionId = row.GetString 3
                    status = status
                    attempts = row.GetInt64 6
                })
        |> List.tryHead

    let recover tx =
        execute tx "UPDATE messages SET run_state=NULL WHERE run_state='private'" []
        |> ignore

        execute tx "UPDATE messages SET run_state='interrupted' WHERE run_state='active'" []
        |> ignore

        execute tx "UPDATE messages SET run_state='held' WHERE queued=1 AND run_state='queued'" []
        |> ignore

    let unresolvedEdit tx (SessionId session) =
        query
            tx
            """SELECT c.task_id FROM edit_claims c LEFT JOIN tasks t ON t.id=c.task_id
               WHERE c.session_id=@session AND t.done IS NOT 0 LIMIT 1"""
            [ "@session", box session ]
            (fun row -> row.GetString 0)
        |> List.tryHead
        |> Option.map (fun id -> $"Edit {id} has an unknown outcome. Stop the host and inspect galatea pending-edits.")

    let private heldInput tx (SessionId session) =
        query
            tx
            """SELECT id FROM messages WHERE session_id=@session AND queued=1 AND run_state='held'
               ORDER BY seq LIMIT 1"""
            [ "@session", box session ]
            (fun row -> row.GetString 0)
        |> List.tryHead
        |> Option.map (fun input -> $"Resume the held run first with galatea resume-run {identity tx}/{input}.")

    let executionBlocker tx session =
        bindingIssue tx session
        |> Option.orElseWith (fun () -> unresolvedEdit tx session)

    let heldReason tx session =
        executionBlocker tx session
        |> Option.orElseWith (fun () -> heldInput tx session)

    let resume tx (MessageId input) =
        query
            tx
            """UPDATE messages SET run_state='queued'
               WHERE id=@input AND run_state='held'
                 AND NOT EXISTS (SELECT 1 FROM messages earlier WHERE earlier.session_id=messages.session_id
                     AND earlier.queued=1 AND earlier.run_state='held' AND earlier.seq < messages.seq)
                 AND EXISTS (SELECT 1 FROM sessions WHERE id=messages.session_id AND closed=0)
               RETURNING session_id"""
            [ "@input", box input ]
            (fun row -> SessionId(row.GetString 0))
        |> List.tryHead
        |> function
            | Some session ->
                match executionBlocker tx session with
                | Some reason -> Error reason
                | None -> Ok session
            | None -> Error "Only the oldest held run of an open Session can resume."

    let active tx (SessionId session) =
        query
            tx
            "SELECT id FROM messages WHERE session_id=@session AND run_state='active'"
            [ "@session", box session ]
            (fun row -> MessageId(row.GetString 0))
        |> List.tryHead

    let beginAttempt tx (MessageId input) =
        execute
            tx
            "UPDATE messages SET attempts=attempts+1 WHERE id=@input AND run_state='active'"
            [ "@input", box input ]
            =
            1

    let answer tx (MessageId input) (MessageId answer) =
        execute
            tx
            """UPDATE messages SET run_state='answered',answer_id=@answer
               WHERE id=@input AND run_state='active' AND EXISTS
                   (SELECT 1 FROM messages a WHERE a.id=@answer AND a.session_id=messages.session_id
                    AND a.kind='assistant' AND a.seq>messages.seq)"""
            [ "@input", box input; "@answer", box answer ]
            =
            1

    let finishUnanswered tx (MessageId input) interrupted =
        execute
            tx
            """UPDATE messages SET run_state=@status WHERE id=@input AND run_state='active'"""
            [
                "@input", box input
                "@status", box (if interrupted then "interrupted" else "failed")
            ]
        |> ignore

    let cancelQueued tx (SessionId session) (MessageId input) =
        execute
            tx
            """UPDATE messages SET queued=0,run_state='cancelled'
               WHERE id=@input AND session_id=@session AND run_state IN ('held','queued')"""
            [ "@session", box session; "@input", box input ]
            =
            1
