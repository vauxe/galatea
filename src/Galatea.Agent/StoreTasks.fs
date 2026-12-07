namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql

module internal StoreTasks =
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

        if doneValue = 0L then
            execute
                transaction
                "UPDATE sessions SET needs_recovery = 1 WHERE needs_recovery = 0 AND id = (SELECT session_id FROM tasks WHERE id = @id);"
                [ "@id", box id ]
            |> ignore

    let setTaskState transaction id state now =
        setTaskStateWithFacts transaction id state now None

    let tasksIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session ORDER BY rowid;"
            [ "@session", box id ]
            readTask

    let inlineToolFacts transaction (message: StoredMessage) (call: string) =
        let (SessionId session) = message.message.session
        let parent = message.message.parent |> Option.map (fun (MessageId id) -> id)

        // Inline replies from one assistant batch form a consecutive chain of results.
        query
            transaction
            """WITH RECURSIVE issuing(id, parent_id, kind) AS (
                   SELECT id, parent_id, kind FROM messages WHERE id = @parent AND session_id = @session
                   UNION ALL
                   SELECT m.id, m.parent_id, m.kind FROM issuing i JOIN messages m ON m.id = i.parent_id
                    WHERE i.kind = 'result' AND m.session_id = @session
               )
               SELECT t.facts FROM issuing i JOIN tasks t ON t.turn_id = i.id
                WHERE i.kind = 'assistant' AND t.session_id = @session AND t.call_id = @call
                  AND t.done = 1 LIMIT 2;"""
            [ "@parent", optional parent; "@session", box session; "@call", box call ]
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
        query
            transaction
            "SELECT 1 FROM tasks WHERE session_id = @session AND done = 0 LIMIT 1;"
            [ "@session", box id ]
            ignore
        |> List.isEmpty
        |> not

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

    let createTask transaction session (MessageId turnId as turn) (call: ToolCall) state =
        let id = newId ()
        let output = FileRef(Path.Combine("tasks", id + ".out"))
        let (SessionId sessionText) = session
        let (FileRef outputText) = output
        let doneValue = doneFlag state

        execute
            transaction
            "INSERT INTO tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output) VALUES (@id, @session, @turn, @call, @name, @arguments, @state, @done, @output);"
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
