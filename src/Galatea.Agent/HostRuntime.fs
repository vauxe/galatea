namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

type internal YieldSignal() =
    let mutable requested = 0
    member _.Request() = Volatile.Write(&requested, 1)
    member _.IsRequested = Volatile.Read(&requested) <> 0

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal CallReply =
    | Answered of TaskReply
    | Inline of TaskId * Outcome
    | Waiting of TaskRecord * reviewedTarget: Target * adapter: ToolAdapter option

[<NoEquality; NoComparison>]
type internal SuspendedTurn =
    {
        replies: (string * CallReply) list
        yieldRequested: YieldSignal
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
    { wake: GroupWake; post: GroupTurnPost }

/// Compound Store and scheduling operations enter the lifecycle boundary before the operation gate.
/// The channel reader only changes in-memory state and never acquires either gate.
type internal HostRuntime(onFault: SessionId -> exn -> unit) =
    let gate = Lock()
    let owner = ScheduleOwner()
    let groupTurns = Dictionary<SessionId, ActiveGroupTurn>()
    let preferOrdinary = HashSet<SessionId>()
    let closing = Lock()
    let mutable stopped = false
    let mutable sealedAdmission = 0
    let mutable state = HostState.empty

    let mutable stepsIdle =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let suspended = Dictionary<SessionId, SuspendedTurn>()

    let activeToolSteps =
        Dictionary<SessionId, Map<string, ToolAdapter> * TaskCompletionSource<unit>>()

    let activeAdapterTasks = Dictionary<TaskId, ToolSpec * Task>()

    let toolChanges = Dictionary<SessionId, Set<string> -> Set<string>>()
    let promptNotifications = Dictionary<TaskId, TaskCompletionSource<unit>>()

    let stepTokens = Dictionary<SessionId, OperationCancellation>()
    let clientTurns = Dictionary<SessionId, ClientTurn>()
    let stepPublications = Dictionary<SessionId, TaskCompletionSource<unit>>()
    let work = Dictionary<SessionId, HashSet<Task>>()
    let mutable budgetRevision = 0L
    let charges = Dictionary<SessionId, RootCharges>()

    let chargeSignal () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let admit mutex refused action =
        if Volatile.Read(&sealedAdmission) = 0 then
            Galatea.Sync.withLock mutex (fun () ->
                if Volatile.Read(&sealedAdmission) = 0 then
                    action ()
                else
                    refused)
        else
            refused

    member _.Stopped = Volatile.Read(&stopped)

    member _.Complete() =
        Galatea.Sync.withLock gate (fun () ->
            owner.Complete()
            Volatile.Write(&stopped, true))

    member _.TrySeal() =
        Interlocked.Exchange(&sealedAdmission, 1) = 0

    member _.Admit(refused, action) = admit gate refused action

    member _.AdmitLifecycle(refused, action) = admit closing refused action

    member _.AdmitLifecycle(action) =
        admit closing (Error "The host is stopping.") action

    member this.Admit(action) =
        this.Admit(Error "The host is stopping.", action)

    member this.RequireAdmission(action) =
        this.Admit(None, fun () -> Some(action ()))
        |> Option.defaultWith (fun () -> raise (ObjectDisposedException("Host", "The host is stopping.")))

    member _.Owner = owner

    member _.BudgetChanged(root) =
        owner.Settle(fun () ->
            budgetRevision <- budgetRevision + 1L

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
                let revision = owner.ReadOrChange(fun () -> budgetRevision)
                let sessions = store.ChargingSessions id

                let admission =
                    owner.ReadOrChange(fun () ->
                        cancellation.ThrowIfCancellationRequested()

                        match sessions with
                        | _ when revision <> budgetRevision -> Ok(Choice2Of2 Task.CompletedTask)
                        | None
                        | Some({ closed = true }, _) -> Error "The Session is closed."
                        | Some(current, root) ->
                            if Loop.budgetSpent current || Loop.budgetSpent root then
                                Error "The Session budget is spent."
                            else
                                match charges.TryGetValue root.id with
                                | true, running when root.budget.IsSome ->
                                    Ok(Choice2Of2(running.released.Task :> Task))
                                | running, entry ->
                                    charges[root.id] <-
                                        if running then
                                            { entry with active = entry.active + 1 }
                                        else
                                            {
                                                active = 1
                                                released = chargeSignal ()
                                            }

                                    let mutable released = 0

                                    let release =
                                        { new IDisposable with
                                            member _.Dispose() =
                                                if Interlocked.Exchange(&released, 1) = 0 then
                                                    owner.Settle(fun () ->
                                                        budgetRevision <- budgetRevision + 1L
                                                        let entry = charges[root.id]

                                                        if entry.active = 1 then
                                                            charges.Remove root.id |> ignore
                                                            entry.released.SetResult()
                                                        else
                                                            charges[root.id] <-
                                                                { entry with active = entry.active - 1 })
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

        owner.ReadOrChange(fun () ->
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
                            owner.DuringSettlement(fun () -> onFault id fault)
                        // boundary: A broken fault subscriber cannot report its own failure through the same channel.
                        with failure ->
                            Diagnostics.Trace.TraceError(
                                $"Session fault publication failed: {failure}. Original fault: {fault}"
                            )
                finally
                    owner.Settle(fun () ->
                        let tasks = work[id]
                        tasks.Remove tracked |> ignore

                        if tasks.Count = 0 then
                            work.Remove id |> ignore

                        drained.SetResult())),
            TaskScheduler.Default
        )
        |> ignore

    member _.HasPendingWork(?session: SessionId) =
        owner.ReadOrChange(fun () ->
            match session with
            | None -> work.Count > 0
            | Some id -> work.ContainsKey id)

    member _.PendingWorkSnapshot(?sessions: SessionId list) =
        owner.ReadOrChange(fun () ->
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

    static member WaitForIdle(timeout: TimeSpan option, pending: unit -> Task array) =
        task {
            let mutable active = pending ()

            if active.Length > 0 && Option.forall (fun wait -> wait > TimeSpan.Zero) timeout then
                use deadline = new CancellationTokenSource()

                let expired =
                    Task.Delay(defaultArg timeout Timeout.InfiniteTimeSpan, deadline.Token)

                let mutable waiting = true

                while active.Length > 0 && waiting do
                    let! _ = Task.WhenAny(Array.append [| expired |] active)
                    waiting <- not expired.IsCompleted
                    active <- pending ()

                deadline.Cancel()

            return active.Length = 0
        }

    member _.Run(action: unit -> 'T) = Galatea.Sync.withLock gate action
    member _.Close(action: unit -> 'T) = Galatea.Sync.withLock closing action
    member _.State = owner.ReadOrChange(fun () -> state)
    member _.StepsIdle = owner.ReadOrChange(fun () -> stepsIdle)

    member _.Transition(change: HostState -> HostState * 'T) =
        owner.ReadOrChange(fun () ->
            let next, result = change state

            if state.stepping.IsEmpty && not next.stepping.IsEmpty then
                stepsIdle <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            elif not state.stepping.IsEmpty && next.stepping.IsEmpty then
                stepsIdle.SetResult()

            state <- next
            result)

    member this.Update(change) =
        this.Transition(fun current -> change current, ())

    member _.BeginInterrupt(id, receipt) =
        owner.Settle(fun () ->
            let scope =
                match receipt, clientTurns.TryGetValue id, groupTurns.TryGetValue id with
                | None, _, _ -> Some InterruptScope.Session
                | Some input, (true, turn), _ when turn.receipt = input -> Some InterruptScope.Receipt
                | Some input, _, (true, active) when active.wake.inputId = input -> Some InterruptScope.Receipt
                | _ -> None

            scope
            |> Option.map (fun scope ->
                match clientTurns.TryGetValue id with
                | true, turn when turn.interrupt <> Some InterruptScope.Session ->
                    clientTurns[id] <- { turn with interrupt = Some scope }
                | _ -> ()

                if scope = InterruptScope.Session then
                    state <- HostState.interrupt id state

                match stepTokens.TryGetValue id with
                | true, token -> Some token
                | _ -> None))

    member _.InterruptSuspended(id) =
        owner.Settle(fun () ->
            match suspended.TryGetValue id with
            | true, turn ->
                suspended[id] <- { turn with interrupted = true }
                Some turn.replies
            | _ -> None)

    member _.FindSuspendedTurn(key) =
        owner.ReadOrChange(fun () -> suspended.TryGetValue key)

    member _.HasSuspendedTurn(key) =
        owner.ReadOrChange(fun () -> suspended.ContainsKey key)

    member _.RemoveSuspendedTurn(key) =
        owner.Settle(fun () -> suspended.Remove key)

    member _.SuspendedTurnValues() =
        owner.ReadOrChange(fun () -> suspended.Values |> Seq.toArray)

    member _.ClearSuspendedTurns() =
        owner.Settle(fun () -> suspended.Clear())

    member _.SetSuspendedTurn key value =
        owner.ReadOrChange(fun () -> suspended[key] <- value)

    member _.SuspendedTurnEntries() =
        owner.ReadOrChange(fun () -> suspended |> Seq.toArray)

    member _.HasToolStep(key) =
        owner.ReadOrChange(fun () -> activeToolSteps.ContainsKey key)

    member _.RemoveToolStep(key) =
        owner.Settle(fun () -> activeToolSteps.Remove key)

    member _.AddToolStep(key, value) =
        owner.ReadOrChange(fun () -> activeToolSteps.Add(key, value))

    member _.ToolStepValues() =
        owner.ReadOrChange(fun () -> activeToolSteps.Values |> Seq.toArray)

    member _.RemoveAdapterTask(key) =
        owner.Settle(fun () -> activeAdapterTasks.Remove key)

    member _.AddAdapterTask(key, value) =
        owner.ReadOrChange(fun () -> activeAdapterTasks.Add(key, value))

    member _.AdapterTaskValues() =
        owner.ReadOrChange(fun () -> activeAdapterTasks.Values |> Seq.toArray)

    member _.FindToolChange(key) =
        owner.ReadOrChange(fun () -> toolChanges.TryGetValue key)

    member _.RemoveToolChange(key) =
        owner.Settle(fun () -> toolChanges.Remove key)

    member _.AddToolChange(key, value) =
        owner.ReadOrChange(fun () -> toolChanges.Add(key, value))

    member _.SetToolChange key value =
        owner.ReadOrChange(fun () -> toolChanges[key] <- value)

    member _.FindPromptNotification(key) =
        owner.ReadOrChange(fun () -> promptNotifications.TryGetValue key)

    member _.HasPromptNotification(key) =
        owner.ReadOrChange(fun () -> promptNotifications.ContainsKey key)

    member _.RemovePromptNotification(key) =
        owner.Settle(fun () -> promptNotifications.Remove key)

    member _.AddPromptNotification(key, value) =
        owner.ReadOrChange(fun () -> promptNotifications.Add(key, value))

    member _.FindStepToken(key) =
        owner.ReadOrChange(fun () -> stepTokens.TryGetValue key)

    member _.RemoveStepToken(key) =
        owner.Settle(fun () -> stepTokens.Remove key)

    member _.AddStepToken(key, value) =
        owner.ReadOrChange(fun () -> stepTokens.Add(key, value))

    member _.SetStepToken key value =
        owner.ReadOrChange(fun () -> stepTokens[key] <- value)

    member _.FindClientTurn(key) =
        owner.ReadOrChange(fun () -> clientTurns.TryGetValue key)

    member _.HasClientTurn(key) =
        owner.ReadOrChange(fun () -> clientTurns.ContainsKey key)

    member _.RemoveClientTurn(key) =
        owner.Settle(fun () -> clientTurns.Remove key)

    member _.AddClientTurn(key, value) =
        owner.ReadOrChange(fun () -> clientTurns.Add(key, value))

    member _.FindStepPublication(key) =
        owner.ReadOrChange(fun () -> stepPublications.TryGetValue key)

    member _.HasStepPublication(key) =
        owner.ReadOrChange(fun () -> stepPublications.ContainsKey key)

    member _.RemoveStepPublication(key) =
        owner.Settle(fun () -> stepPublications.Remove key)

    member _.AddStepPublication(key, value) =
        owner.Settle(fun () -> stepPublications.Add(key, value))

    member _.StepPublicationValues() =
        owner.ReadOrChange(fun () -> stepPublications.Values |> Seq.toArray)

    member _.StepPublicationCount() =
        owner.ReadOrChange(fun () -> stepPublications.Count)

    member _.GroupActivity() =
        owner.ReadOrChange(fun () ->
            state.stepping, groupTurns.Values |> Seq.map (fun turn -> turn.wake.inputId) |> Set.ofSeq)

    member _.FindGroupTurn(key) =
        owner.ReadOrChange(fun () -> groupTurns.TryGetValue key)

    member _.HasGroupTurn(key) =
        owner.ReadOrChange(fun () -> groupTurns.ContainsKey key)

    member _.RemoveGroupTurn(key) =
        owner.Settle(fun () -> groupTurns.Remove key)

    member _.SetGroupTurn key value =
        owner.ReadOrChange(fun () -> groupTurns[key] <- value)

    member _.GroupTurnEntries() =
        owner.ReadOrChange(fun () -> groupTurns |> Seq.toArray)

    member _.HasOrdinaryPreference(key) =
        owner.ReadOrChange(fun () -> preferOrdinary.Contains key)

    member _.RemoveOrdinaryPreference(key) =
        owner.Settle(fun () -> preferOrdinary.Remove key)

    member _.AddOrdinaryPreference(key) =
        owner.ReadOrChange(fun () -> preferOrdinary.Add key)
