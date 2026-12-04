namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type internal CallReply =
    | Answered of TaskReply
    | Inline of TaskId * Outcome
    | Waiting of TaskRecord * reviewedTarget: Target * adapter: ToolAdapter option

type internal SuspendedTurn =
    {
        replies: (string * CallReply) list
        yieldRequested: int ref
        interrupted: bool
        settled: TaskCompletionSource<unit>
    }

[<RequireQualifiedAccess>]
type DeleteSessionError =
    | NotFound
    | ActiveSubtree
    | StorageFailure of string
    | Stopping

[<RequireQualifiedAccess>]
type internal InterruptScope =
    | Session
    | Receipt

type internal ClientTurn =
    {
        receipt: MessageId
        interrupt: InterruptScope option
    }

[<RequireQualifiedAccess>]
type internal GroupTurnPost =
    | Unposted
    | Published of seq: int64
    | WaitRequested of seq: int64
    | Settled

type internal ActiveGroupTurn =
    {
        wake: GroupWake
        post: GroupTurnPost
        finalReply: (MessageId * string) option
    }

/// Lock order is lifecycle, scheduling, task runner, Store. Callbacks publish after scheduling is released.
type internal HostRuntime(onFault: SessionId -> exn -> unit) =
    let gate = obj ()
    let closing = obj ()
    let mutable state = HostState.empty

    let mutable stepsIdle =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let suspended = Dictionary<SessionId, SuspendedTurn>()

    let activeToolSteps =
        Dictionary<SessionId, Map<string, ToolAdapter> * TaskCompletionSource<unit>>()

    let activeAdapterTasks = Dictionary<TaskId, ToolSpec * Task>()

    let toolChanges = Dictionary<SessionId, Set<string> -> Set<string>>()
    let promptNotifications = Dictionary<TaskId, TaskCompletionSource<unit>>()

    let stepTokens = Dictionary<SessionId, CancellationTokenSource>()
    let clientTurns = Dictionary<SessionId, ClientTurn>()
    let stepPublications = Dictionary<SessionId, TaskCompletionSource<unit>>()
    let work = Dictionary<SessionId, HashSet<Task>>()
    let charges = Dictionary<SessionId, RootCharges>()

    let chargeSignal () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.BudgetChanged(root) =
        lock gate (fun () ->
            match charges.TryGetValue root with
            | true, entry ->
                charges[root] <-
                    { entry with
                        released = chargeSignal ()
                    }

                entry.released.SetResult()
            | false, _ -> ())

    member _.AcquireCharge(store: Store, id, cancellation: CancellationToken) =
        let rec acquire () =
            task {
                let admission =
                    lock gate (fun () ->
                        cancellation.ThrowIfCancellationRequested()

                        match store.ChargingSessions id with
                        | None
                        | Some({ closed = true }, _) -> Error "The Session is closed."
                        | Some(current, root) ->
                            if Loop.budgetSpent current || Loop.budgetSpent root then
                                Error "The Session budget is spent."
                            else
                                match charges.TryGetValue root.id with
                                | true, running when root.budget.IsSome -> Ok(Choice2Of2 running.released.Task)
                                | running, entry ->
                                    charges[root.id] <-
                                        if running then
                                            { entry with active = entry.active + 1 }
                                        else
                                            {
                                                active = 1
                                                released = chargeSignal ()
                                            }

                                    let release =
                                        { new IDisposable with
                                            member _.Dispose() =
                                                lock gate (fun () ->
                                                    let entry = charges[root.id]

                                                    if entry.active = 1 then
                                                        charges.Remove root.id |> ignore
                                                        entry.released.SetResult()
                                                    else
                                                        charges[root.id] <- { entry with active = entry.active - 1 })
                                        }

                                    Ok(Choice1Of2 release))

                match admission with
                | Error reason -> return Error reason
                | Ok(Choice1Of2 lease) -> return Ok lease
                | Ok(Choice2Of2 released) ->
                    do! released.WaitAsync cancellation
                    return! acquire ()
            }

        acquire ()

    member this.ChargeTurn
        (store: Store, id, cancellation: CancellationToken, invoke: unit -> Task<Result<AssistantTurn, ProviderError>>)
        =
        task {
            match! this.AcquireCharge(store, id, cancellation) with
            | Error reason ->
                return
                    Error
                        {
                            kind = ProviderErrorKind.Unavailable
                            started = true
                            message = reason
                            retryAfter = None
                        }
            | Ok lease ->
                use _lease = lease
                let! result = invoke ()
                result |> Result.iter (fun turn -> store.AddSpend(id, turn.usage))
                return result
        }


    member _.Track(id, running: Task, ?taskId: TaskId) =
        let drained =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let tracked = drained.Task :> Task

        lock gate (fun () ->
            match work.TryGetValue id with
            | true, tasks -> tasks.Add tracked |> ignore
            | false, _ -> work.Add(id, HashSet([ tracked ])))

        running.ContinueWith(
            (fun (completed: Task) ->
                try
                    if completed.IsFaulted then
                        let cause = (nonNull completed.Exception).GetBaseException()

                        let fault =
                            match taskId with
                            | Some(TaskId task) ->
                                System.IO.IOException(
                                    $"Tool task %s{task} failed during completion: %s{cause.Message}",
                                    cause
                                )
                                :> exn
                            | None -> cause

                        try
                            onFault id fault
                        // boundary: A broken fault subscriber cannot report its own failure through the same channel.
                        with failure ->
                            Diagnostics.Trace.TraceError(
                                $"Session fault publication failed: {failure}. Original fault: {fault}"
                            )
                finally
                    lock gate (fun () ->
                        let tasks = work[id]
                        tasks.Remove tracked |> ignore

                        if tasks.Count = 0 then
                            work.Remove id |> ignore

                        drained.SetResult())),
            TaskScheduler.Default
        )
        |> ignore

    member _.HasPendingWork(?session: SessionId) =
        lock gate (fun () ->
            match session with
            | None -> work.Count > 0
            | Some id -> work.ContainsKey id)

    member _.PendingWorkSnapshot(?sessions: SessionId list) =
        lock gate (fun () ->
            let groups =
                match sessions with
                | None -> work.Values :> seq<_>
                | Some ids ->
                    ids
                    |> Seq.choose (fun id ->
                        match work.TryGetValue id with
                        | true, tasks -> Some tasks
                        | _ -> None)

            groups |> Seq.collect id |> Seq.toArray)

    static member WaitForIdle(timeout: TimeSpan, pending: unit -> Task array) =
        task {
            let mutable active = pending ()

            if active.Length > 0 && timeout > TimeSpan.Zero then
                use deadline = new CancellationTokenSource()
                let expired = Task.Delay(timeout, deadline.Token)
                let mutable waiting = true

                while active.Length > 0 && waiting do
                    let! _ = Task.WhenAny(Array.append [| expired |] active)
                    waiting <- not expired.IsCompleted
                    active <- pending ()

                deadline.Cancel()

            return active.Length = 0
        }

    member _.Run(action: unit -> 'T) = lock gate action
    member _.Close(action: unit -> 'T) = lock closing action
    member _.State = state
    member _.StepsIdle = stepsIdle

    member _.Transition(change: HostState -> HostState * 'T) =
        lock gate (fun () ->
            let next, result = change state

            if state.stepping.IsEmpty && not next.stepping.IsEmpty then
                stepsIdle <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            elif not state.stepping.IsEmpty && next.stepping.IsEmpty then
                stepsIdle.SetResult()

            state <- next
            result)

    member this.Update(change) =
        this.Transition(fun current -> change current, ())

    member _.Suspended = suspended
    member _.ActiveToolSteps = activeToolSteps
    member _.ActiveAdapterTasks = activeAdapterTasks
    member _.ToolChanges = toolChanges
    member _.PromptNotifications = promptNotifications
    member _.StepTokens = stepTokens
    member val GroupTurns = Dictionary<SessionId, ActiveGroupTurn>()
    member val PreferOrdinary = HashSet<SessionId>()
    member _.ClientTurns = clientTurns
    member _.StepPublications = stepPublications

    member _.RecordInterrupt(id, scope) =
        match clientTurns.TryGetValue id with
        | true, turn when turn.interrupt <> Some InterruptScope.Session ->
            clientTurns[id] <- { turn with interrupt = Some scope }
        | _ -> ()
