namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql
open StoreSessions
open StoreMessages
open StoreTasks

module internal StoreRecovery =
    let hasUnreportedBackgroundTask transaction (SessionId id) =
        hasRow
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

    let recoveryPlan transaction (current: Session) plan =
        let path =
            pathIn transaction current.id current.head true false
            @ queuedReportsIn transaction current.id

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

    let markChildReported tx (SessionId child as session) (MessageId headId) =
        StoreRuns.finishPrivate tx session

        execute
            tx
            """UPDATE messages SET report_to=NULL WHERE session_id=@child AND queued=0
                      AND report_to IS NOT NULL"""
            [ "@child", box child ]
        |> ignore

        execute
            tx
            "UPDATE sessions SET parent_reported_id = @headId WHERE id = @child"
            [ "@headId", box headId; "@child", box child ]
        |> ignore

    let parentForReport tx (child: Session) =
        match child.lineage with
        | SessionLineage.Child(parent, origin) when isOnBranch tx parent None true origin ->
            let (SessionId id) = child.id

            let sender =
                query
                    tx
                    """SELECT origin_id FROM messages WHERE session_id=@id AND report_to IS NOT NULL AND queued=0
                            AND kind='peer' ORDER BY seq DESC LIMIT 1"""
                    [ "@id", box id ]
                    (fun r -> text r 0 |> Option.map MessageId)
                |> List.tryHead
                |> Option.flatten

            sessionIn tx parent
            |> Option.filter (fun s -> not s.closed && Option.forall (isOnBranch tx parent None true) sender)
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
                    let parent = parentForReport tx child
                    markChildReported tx childId head.id

                    parent
                    |> Option.map (fun parent ->
                        queueMessage tx parent.id 1L (Admission.Internal None) (childReport childId parts) now
                        |> ignore

                        parent.id))
            | None -> None
        | _ -> None
