namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql
open StoreSessions
open StoreMessages
open StoreTasks

module internal StoreRecovery =
    let activeRecoveryMessages transaction (SessionId id) =
        query
            transaction
            ("""WITH RECURSIVE latest(id, parent_id, kind, depth) AS (
                    SELECT m.id, m.parent_id, m.kind, 0 FROM sessions s JOIN messages m ON m.id = s.head_id
                    WHERE s.id = @session
                    UNION ALL
                    SELECT m.id, m.parent_id, m.kind, l.depth + 1 FROM latest l JOIN messages m ON m.id = l.parent_id
                    WHERE l.kind <> 'assistant' AND m.session_id = @session AND m.queued = 0
                )
                SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                FROM latest l CROSS JOIN messages m ON m.id = l.id
                WHERE l.kind IN ('assistant', 'result') ORDER BY l.depth DESC;""")
            [ "@session", box id ]
            readMessage

    let hasUnreportedBackgroundTask transaction (SessionId id) =
        query
            transaction
            """WITH RECURSIVE background(parent_id, kind, task_id) AS (
                   SELECT event.parent_id, event.kind, event.background_task_id
                   FROM sessions s JOIN messages head ON head.id = s.head_id
                   JOIN messages event ON event.id = head.last_background_id WHERE s.id = @session
                   UNION ALL
                   SELECT event.parent_id, event.kind, event.background_task_id
                   FROM background b JOIN messages parent ON parent.id = b.parent_id
                   JOIN messages event ON event.id = parent.last_background_id
               ), unreported(task_id) AS (
                   SELECT task_id FROM background WHERE kind = 'result'
                   EXCEPT SELECT task_id FROM background WHERE kind = 'task'
                   EXCEPT SELECT background_task_id FROM messages
                       WHERE session_id = @session AND queued = 1 AND kind = 'task'
               )
               SELECT 1 FROM unreported u JOIN tasks t ON t.id = u.task_id
               WHERE t.session_id = @session LIMIT 1;"""
            [ "@session", box id ]
            ignore
        |> List.isEmpty
        |> not

    let recoveryPlan transaction (current: Session) plan =
        let (SessionId id) = current.id

        let queuedReports =
            query
                transaction
                $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 1 AND kind = 'task' ORDER BY seq;"
                [ "@session", box id ]
                readMessage

        let path = pathIn transaction current.id current.head true false @ queuedReports
        plan (tasksIn transaction current.id) path

    let isEmpty (plan: RecoveryPlan) =
        plan.settle.IsEmpty && plan.results.IsEmpty && plan.notices.IsEmpty

    let markClean transaction (SessionId id) =
        execute transaction "UPDATE sessions SET needs_recovery = 0 WHERE id = @id;" [ "@id", box id ]
        |> ignore

    let applyRecovery transaction (current: Session) (plan: RecoveryPlan) now =
        for task, outcome in plan.settle do
            setTaskState transaction task (TaskState.Done outcome) now

        let messages =
            [
                for callId, reply in plan.results do
                    MessageBody.Result(callId, reply), None, now

                if not current.closed then
                    for task, parts in plan.notices do
                        MessageBody.Input(Source.Task task, parts), None, now
            ]

        if messages.IsEmpty then
            []
        else
            appendAfter transaction current.id current.head messages

    let unreportedHead tx (SessionId id) =
        query
            tx
            $"SELECT %s{messageColumns} FROM messages WHERE id =
                  (SELECT head_id FROM sessions WHERE id=@id AND head_id IS NOT parent_reported_id)"
            [ "@id", box id ]
            readMessage
        |> List.tryHead

    let markChildReported tx (SessionId child) (MessageId headId) =
        execute
            tx
            "UPDATE sessions SET parent_reported_id = @headId WHERE id = @child"
            [ "@headId", box headId; "@child", box child ]
        |> ignore

    let parentForReport tx (child: Session) =
        match child.lineage with
        | SessionLineage.Child(parent, origin) when isOnBranch tx parent None true origin ->
            sessionIn tx parent |> Option.filter (fun s -> not s.closed)
        | _ -> None

    let childReport child parts =
        MessageBody.Input(Source.Peer(PeerOrigin.Session child), parts)

    /// Queues the child's unreported final answer to its open parent and returns the parent.
    let deliverChildReport tx childId now allowClosedAutoClose =
        match sessionIn tx childId with
        | Some child when
            (not child.closed || (allowClosedAutoClose && child.autoClose))
            && child.parent.IsSome
            ->
            match unreportedHead tx childId with
            | Some head ->
                ChildReport.parts head.body
                |> Option.bind (fun parts ->
                    markChildReported tx childId head.id

                    parentForReport tx child
                    |> Option.map (fun parent ->
                        queueMessage tx parent.id 1L None None (childReport childId parts) now |> ignore
                        parent.id))
            | None -> None
        | _ -> None
