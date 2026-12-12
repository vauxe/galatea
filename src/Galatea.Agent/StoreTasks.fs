namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql

[<RequireQualifiedAccess>]
type internal WriteTarget =
    | None
    | Edit of path: string
    | Opaque

module internal StoreTasks =
    let maxEditClaims = 64

    let private readTaskWith readState (reader: SqliteDataReader) =
        {
            id = TaskId(reader.GetString 0)
            session = SessionId(reader.GetString 1)
            turn = MessageId(reader.GetString 9)
            callId = reader.GetString 2
            name = reader.GetString 3
            arguments = reader.GetString 4
            state = readState (reader.GetString 5)
            facts = text reader 10 |> Option.map TaskFactsJson.read
            output = FileRef(reader.GetString 6)
            startedAt = integer reader 7 |> Option.map ofUnix
            finishedAt = integer reader 8 |> Option.map ofUnix
        }

    let readTask = readTaskWith StoreJson.decodeTaskState
    let readActiveTask = readTaskWith StoreJson.decodeActiveTaskState

    let taskColumns =
        "id, session_id, call_id, name, arguments, state, output, started_at, finished_at, turn_id, facts"

    let doneFlag =
        function
        | TaskState.Done _ -> 1L
        | _ -> 0L

    let taskStateIn transaction (TaskId id) =
        query transaction "SELECT state FROM tasks WHERE id = @id;" [ "@id", box id ] (fun reader ->
            StoreJson.decodeTaskState (reader.GetString 0))
        |> List.tryHead

    let setTaskStateWithFacts transaction (TaskId id) state now (facts: TaskFacts option) =
        let doneValue = doneFlag state

        execute
            transaction
            """UPDATE tasks SET state = @state, done = @done, facts = @facts,
                   report_reserved = CASE WHEN @done=1 THEN 0 ELSE report_reserved END,
                   started_at = CASE WHEN @running = 1 AND started_at IS NULL THEN @now ELSE started_at END,
                   finished_at = CASE WHEN @done = 1 THEN @now ELSE finished_at END
               WHERE id = @id;"""
            [
                "@facts", optional (Option.map TaskFactsJson.write facts)
                "@state", box (StoreJson.encodeTaskState state)
                "@running",
                box (
                    if state = (TaskState.Active ActiveTaskState.Running) then
                        1L
                    else
                        0L
                )
                "@done", box doneValue
                "@now", box (toUnix now)
                "@id", box id
            ]
        |> ignore

        match state with
        | TaskState.Done(Outcome.Unknown _) ->
            // Keep the claim until an operator has observed the file with the host stopped.
            execute
                transaction
                """UPDATE messages SET run_state='held' WHERE queued=1 AND run_state='queued'
                   AND session_id=(SELECT session_id FROM edit_claims WHERE task_id=@id)"""
                [ "@id", box id ]
            |> ignore
        | TaskState.Done _ ->
            execute transaction "DELETE FROM edit_claims WHERE task_id=@id" [ "@id", box id ]
            |> ignore
        | TaskState.Active _ ->
            execute
                transaction
                "UPDATE sessions SET needs_recovery = 1 WHERE needs_recovery = 0 AND id = (SELECT session_id FROM tasks WHERE id = @id);"
                [ "@id", box id ]
            |> ignore

    let setTaskState transaction id state now =
        setTaskStateWithFacts transaction id state now None

    let hasEditClaim tx =
        hasRow tx "SELECT 1 FROM edit_claims LIMIT 1" []

    let hasOpaqueWriter tx =
        hasRow tx "SELECT 1 FROM tasks WHERE done=0 AND opaque_write=1 LIMIT 1" []

    let grant tx (TaskId id as task) target now =
        let claim () =
            match target with
            | WriteTarget.None -> Ok()
            | WriteTarget.Opaque
            | WriteTarget.Edit _ when hasRow tx "SELECT 1 FROM worktree_apply" [] ->
                Error(Outcome.Denied "A checkout apply is outstanding. Wait for it or inspect galatea pending-apply.")
            | WriteTarget.Opaque ->
                if hasEditClaim tx then
                    Error(Outcome.Denied "A file edit is outstanding. Finish or reconcile it before another write.")
                else
                    execute tx "UPDATE tasks SET opaque_write=1 WHERE id=@task" [ "@task", box id ]
                    |> ignore

                    Ok()
            | WriteTarget.Edit _ when hasOpaqueWriter tx ->
                Error(Outcome.Denied "A running tool may write this file. Wait for it to finish before editing.")
            | WriteTarget.Edit path ->
                let existing =
                    query tx "SELECT path FROM edit_claims LIMIT @max" [ "@max", box maxEditClaims ] (fun row ->
                        row.GetString 0)

                if existing.Length >= maxEditClaims then
                    Error(Outcome.Denied "Too many outstanding edits. Check galatea pending-edits.")
                elif
                    existing
                    |> List.exists (fun other ->
                        Galatea.HostPaths.protects other path || Galatea.HostPaths.protects path other)
                then
                    Error(Outcome.Denied "This file has an outstanding edit. Check galatea pending-edits.")
                else
                    execute
                        tx
                        """INSERT INTO edit_claims(task_id,session_id,path)
                           SELECT id,session_id,@path FROM tasks WHERE id=@id"""
                        [ "@id", box id; "@path", box path ]
                    |> ignore

                    Ok()

        match taskStateIn tx task with
        | Some(TaskState.Active(ActiveTaskState.Pending | ActiveTaskState.Approved)) ->
            claim ()
            |> Result.map (fun () -> setTaskState tx task (TaskState.Active ActiveTaskState.Running) now)
        | _ -> Error Outcome.Cancelled

    let tasksIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session ORDER BY rowid;"
            [ "@session", box id ]
            readTask

    // Inline replies from one assistant batch form a consecutive chain of results.
    let private issuingBranch = StoreMessages.branchThrough " AND b.kind = 'result'"

    let inlineToolFacts transaction (message: StoredMessage) (call: string) =
        query
            transaction
            (issuingBranch
             + """ SELECT t.facts FROM branch b JOIN tasks t ON t.turn_id = b.id
                   WHERE b.kind = 'assistant' AND t.session_id = @session AND t.call_id = @call
                     AND t.done = 1 LIMIT 2;""")
            (("@call", box call)
             :: StoreMessages.branchParameters message.message.session message.message.parent true false)
            (fun reader -> text reader 0)
        |> function
            | [ Some facts ] -> Some(TaskFactsJson.read facts)
            | _ -> None

    let pageTasks transaction (SessionId session) (messages: StoredMessage list) =
        let turns, explicitIds =
            messages
            |> List.fold
                (fun (turns, ids) stored ->
                    match stored.message.body with
                    | MessageBody.Assistant { calls = _ :: _ } ->
                        let (MessageId id) = stored.message.id
                        id :: turns, ids
                    | MessageBody.Result(_, TaskReply.Started(TaskId task, _)) -> turns, task :: ids
                    | _ -> turns, ids)
                ([], [])

        match turns, explicitIds with
        | [], [] -> []
        | _ ->
            query
                transaction
                $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session
                  AND (turn_id IN (SELECT value FROM json_each(@turns)) OR id IN (SELECT value FROM json_each(@tasks)))
                  ORDER BY rowid;"
                [
                    "@session", box session
                    "@turns", box (StoreJson.strings turns)
                    "@tasks", box (StoreJson.strings explicitIds)
                ]
                readTask

    let unfinishedTasksIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session AND done = 0 ORDER BY rowid;"
            [ "@session", box id ]
            readActiveTask

    let hasUnfinishedIn transaction (SessionId id) =
        hasRow
            transaction
            "SELECT 1 FROM tasks WHERE session_id = @session AND done = 0 LIMIT 1;"
            [ "@session", box id ]

    let unfinishedTasksBySession transaction sessions =
        let ids = sessions |> List.map (fun (SessionId id) -> id)

        match ids with
        | [] -> Map.empty
        | _ ->
            query
                transaction
                $"SELECT %s{taskColumns} FROM tasks WHERE done = 0 AND session_id IN (SELECT value FROM json_each(@ids)) ORDER BY rowid;"
                [ "@ids", box (StoreJson.strings ids) ]
                readActiveTask
            |> List.groupBy _.session
            |> Map.ofList

    let createTask transaction session (MessageId turnId as turn) (call: ToolCall) state reserve =
        let id = newId ()
        let output = FileRef(Path.Combine("tasks", id + ".out"))
        let (SessionId sessionText) = session
        let (FileRef outputText) = output
        let doneValue = doneFlag state

        execute
            transaction
            "INSERT INTO tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, report_reserved) VALUES (@id, @session, @turn, @call, @name, @arguments, @state, @done, @output, @reserve);"
            [
                "@id", box id
                "@session", box sessionText
                "@turn", box turnId
                "@call", box call.id
                "@name", box call.name
                "@arguments", box call.arguments
                "@state", box (StoreJson.encodeTaskState state)
                "@done", box doneValue
                "@output", box outputText
                "@reserve", box reserve
            ]
        |> ignore

        if doneValue = 0L then
            execute
                transaction
                "UPDATE sessions SET needs_recovery = 1 WHERE id = @session AND needs_recovery = 0;"
                [ "@session", box sessionText ]
            |> ignore

        {
            id = TaskId id
            session = session
            turn = turn
            callId = call.id
            name = call.name
            arguments = call.arguments
            state = state
            facts = None
            output = output
            startedAt = None
            finishedAt = None
        }
