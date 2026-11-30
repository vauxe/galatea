namespace Galatea.Agent

open System

module internal Recovery =
    let interrupted = "The host stopped before this task finished."

    let internal interruptionFor (task: TaskRecord) =
        if task.name = BuiltInTool.Agent then
            "The host stopped before this child agent finished. Its final answer is unknown. Use session_query to query messages and tasks by the child session_id, then either resume it with agent_send or start a new agent."
        else
            interrupted

    let private reconcile interruption (tasks: TaskRecord list) (path: Message list) =
        let outcome (task: TaskRecord) =
            match task.state with
            | _ when task.name = BuiltInTool.Todo -> Outcome.Cancelled
            | TaskState.Running -> Outcome.Unknown(interruption task)
            | TaskState.Pending
            | TaskState.Approved
            | TaskState.WaitingForPermission _
            | TaskState.WaitingForAnswer -> Outcome.Cancelled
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
            | { id = id
                body = MessageBody.Assistant turn } :: _ -> Some id, turn.calls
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

        { settle =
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
                        | TaskState.Running -> [ Part.Text(interruption task) ]
                        | TaskState.Pending
                        | TaskState.Approved
                        | TaskState.WaitingForPermission _
                        | TaskState.WaitingForAnswer -> [ Part.Text "The task was cancelled before it started." ]

                    Some(task.id, parts)
                else
                    None) }

    let internal plan = reconcile interruptionFor

    let internal close =
        reconcile (fun _ -> "The Session closed before this task finished.")

    let internal apply (store: Store) (session: SessionId) (plan: RecoveryPlan) (now: DateTimeOffset) =
        store.ApplyRecovery(session, plan, now)

    let internal recover (store: Store) (sessions: Session list) (now: DateTimeOffset) =
        for session in sessions do
            store.Recover(session.id, plan, now) |> ignore
