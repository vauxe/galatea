namespace Galatea.Agent

open System

module internal Recovery =
    let interrupted = "The host stopped before this task finished."

    let private reconcile interruption (tasks: TaskRecord list) (path: Message list) =
        let outcome (task: TaskRecord) =
            match task.state with
            | _ when task.name = BuiltInTool.Todo -> Outcome.Cancelled
            | (TaskState.Active ActiveTaskState.Running) -> Outcome.Unknown(interruption)
            | (TaskState.Active ActiveTaskState.Pending)
            | (TaskState.Active ActiveTaskState.Approved)
            | (TaskState.Active(ActiveTaskState.WaitingForPermission _))
            | (TaskState.Active ActiveTaskState.WaitingForAnswer) -> Outcome.Cancelled
            | TaskState.Done result -> result

        let latest =
            match
                path
                |> List.tryFindIndexBack (fun message ->
                    match message.body with
                    | MessageBody.Assistant _ -> true
                    | _ -> false)
            with
            | Some index -> List.skip index path
            | None -> []

        let turnId, latestCalls =
            match latest with
            | {
                  id = id
                  body = MessageBody.Assistant turn
              } :: _ -> Some id, turn.calls
            | _ -> None, []

        let paired =
            latest
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Result(id, _) -> Some id
                | _ -> None)
            |> Set.ofList

        let issuedTasks =
            tasks
            |> List.filter (fun task -> Some task.turn = turnId)
            |> List.map (fun task -> (task.callId, task.name, task.arguments), task)
            |> Map.ofList

        let started =
            path
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Result(_, TaskReply.Started(task, _)) -> Some task
                | _ -> None)
            |> Set.ofList

        let reported =
            path
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Input(Source.Task task, _) -> Some task
                | _ -> None)
            |> Set.ofList

        {
            settle =
                tasks
                |> List.choose (fun task ->
                    match task.state with
                    | TaskState.Done result when
                        task.name = BuiltInTool.Todo
                        && result <> Outcome.Cancelled
                        && Some task.turn = turnId
                        && not (paired.Contains task.callId)
                        ->
                        Some(task.id, Outcome.Cancelled)
                    | TaskState.Done _ -> None
                    | _ -> Some(task.id, outcome task))
            results =
                latestCalls
                |> List.filter (fun call -> not (paired.Contains call.id))
                |> List.map (fun call ->
                    let reply =
                        match Map.tryFind (call.id, call.name, call.arguments) issuedTasks with
                        | _ when call.name = BuiltInTool.Todo -> TaskReply.Finished Outcome.Cancelled
                        | Some task when reported.Contains task.id -> TaskReply.Started(task.id, task.output)
                        | Some task -> TaskReply.Finished(outcome task)
                        | None -> TaskReply.Finished Outcome.Cancelled

                    call.id, reply)
            notices =
                tasks
                |> List.choose (fun task ->
                    if started.Contains task.id && not (reported.Contains task.id) then
                        let parts =
                            match task.state with
                            | TaskState.Done result -> Loop.describeOutcome task result
                            | (TaskState.Active ActiveTaskState.Running) -> [ Part.Text(interruption) ]
                            | (TaskState.Active ActiveTaskState.Pending)
                            | (TaskState.Active ActiveTaskState.Approved)
                            | (TaskState.Active(ActiveTaskState.WaitingForPermission _))
                            | (TaskState.Active ActiveTaskState.WaitingForAnswer) ->
                                [ Part.Text "The task was cancelled before it started." ]

                        Some(task.id, parts)
                    else
                        None)
        }

    let internal plan = reconcile interrupted

    let internal close = reconcile "The Session closed before this task finished."

    let internal recover (store: Store) (sessions: Session list) (now: DateTimeOffset) =
        for session in sessions do
            store.Recover(session.id, plan, now) |> ignore

[<AutoOpen>]
module PrivateChildRecovery =
    open StoreSql
    open StoreSessions
    open StoreMessages

    type private ChildRecovery =
        | Finished of MessageId * Part list
        | Interrupted

    open StoreRecovery

    type Store with
        member store.RecoverPrivateChildren(now: DateTimeOffset) =
            store.Write(fun tx ->
                let children =
                    query
                        tx
                        $"SELECT %s{sessionColumns} FROM sessions WHERE (closed=0 OR (auto_close=1 AND head_id IS NOT parent_reported_id)) AND parent_id IS NOT NULL ORDER BY created_at,id"
                        []
                        readSession

                let pending =
                    children
                    |> List.choose (fun child ->
                        let queued =
                            query
                                tx
                                "SELECT 1 FROM messages WHERE session_id=@session AND queued=1 LIMIT 1"
                                [ GroupRows.session child.id ]
                                ignore

                        if not child.closed && not queued.IsEmpty then
                            Some(child, Interrupted)
                        else
                            unreportedHead tx child.id
                            |> Option.bind (fun head ->
                                if not child.closed && Loop.needsStep (Some head.body) then
                                    Some(child, Interrupted)
                                else
                                    ChildReport.parts head.body
                                    |> Option.map (fun parts -> child, Finished(head.id, parts))))

                for child, state in pending do
                    let headId, parts =
                        match state with
                        | Finished(head, parts) ->
                            if child.autoClose && not child.closed then
                                closeSession tx child.id now

                            head, parts
                        | Interrupted ->
                            attachQueued tx child.id |> ignore
                            let current = (sessionIn tx child.id).Value
                            let notice = MessageBody.Notice "The host stopped before this child turn finished."

                            let head =
                                appendAfter tx child.id current.head [ notice, None, now ] |> List.exactlyOne

                            let (SessionId cid) = child.id

                            head.message.id,
                            [
                                Part.Text
                                    $"The host stopped before child Session %s{cid} finished. Its final answer is unknown. Use session_query to inspect its messages and tasks, then resume with agent_send or close it with agent_manage."
                            ]

                    markChildReported tx child.id headId

                    match parentForReport tx child with
                    | Some parent ->
                        appendAfter tx parent.id parent.head [ childReport child.id parts, None, now ]
                        |> ignore
                    | None -> ())

module internal StartupRecovery =
    let run (store: Store) now reconcile =
        store.RecoverSessionDirectories()
        store.ReclaimDeletedDirectories()
        Recovery.recover store (store.RecoveryCandidates()) now
        store.RecoverGroupWakes now
        store.RecoverPrivateChildren now
        reconcile ()
