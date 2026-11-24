namespace Galatea.Agent

open System

module internal Recovery =
    let interrupted = "The host stopped before this task finished."

    let internal interruptionFor (task: TaskRecord) =
        if task.name = BuiltInTool.Agent then
            "The host stopped before this child agent finished. Its final answer is unknown. Use session_history (inspect or read) to check the child Session's progress, then either resume it with agent_send or start a new agent."
        else
            interrupted

    let private reconcile interruption (tasks: TaskRecord list) (path: Message list) =
        let outcome (task: TaskRecord) =
            match task.state with
            | TaskState.Running -> Outcome.Unknown(interruption task)
            | TaskState.Pending
            | TaskState.Approved
            | TaskState.WaitingForPermission _
            | TaskState.WaitingForAnswer -> Outcome.Cancelled
            | TaskState.Done result -> result

        let before, latest =
            match
                path
                |> List.tryFindIndexBack (fun message ->
                    match message.body with
                    | MessageBody.Assistant _ -> true
                    | _ -> false)
            with
            | Some index -> List.splitAt index path
            | None -> path, []

        let turnId, latestCalls =
            match latest with
            | { id = id
                body = MessageBody.Assistant turn } :: _ -> Some id, turn.calls
            | _ -> None, []

        let pairedCalls messages =
            messages
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Result(id, _) -> Some id
                | _ -> None)
            |> Set.ofList

        let paired = pairedCalls latest
        let earlierCalls = pairedCalls before

        let issuedTasks =
            tasks
            |> List.filter (fun task ->
                match task.origin with
                | TaskOrigin.IssuedBy turn -> Some turn = turnId
                | TaskOrigin.Unrecorded -> not (earlierCalls.Contains task.callId))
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
                | TaskState.Done _ -> None
                | _ -> Some(task.id, outcome task))
          results =
            latestCalls
            |> List.filter (fun call -> not (paired.Contains call.id))
            |> List.map (fun call ->
                let reply =
                    match Map.tryFind (call.id, call.name, call.arguments) issuedTasks with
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
