namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

type internal YieldSignal() =
    let mutable requested = 0
    member _.Request() = Volatile.Write(&requested, 1)
    member _.IsRequested = Volatile.Read(&requested) <> 0

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal SettledCallReply =
    | Answered of TaskReply
    | Inline of TaskId * Outcome

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal CallReply =
    | Settled of SettledCallReply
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

[<RequireQualifiedAccess>]
type private ActiveTurn =
    | Client of ClientTurn
    | Group of ActiveGroupTurn

[<NoEquality; NoComparison>]
type private Step =
    {
        cancellation: OperationCancellation option
        rerun: bool
    }

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type private SessionPhase =
    | Idle
    | Stepping of Step * SuspendedTurn option
    | Suspended of SuspendedTurn
    | Publishing of TaskCompletionSource<unit> * Step option * SuspendedTurn option
    | Rewinding of Task * SessionPhase
    | Deleting of Task * SessionPhase

module private SessionPhase =
    let rec activity =
        function
        | SessionPhase.Idle -> None, None, None
        | SessionPhase.Stepping(step, suspended) -> Some step, suspended, None
        | SessionPhase.Suspended turn -> None, Some turn, None
        | SessionPhase.Publishing(signal, step, suspended) -> step, suspended, Some signal
        | SessionPhase.Rewinding(_, phase)
        | SessionPhase.Deleting(_, phase) -> activity phase

    let rec change transform =
        function
        | SessionPhase.Rewinding(task, phase) -> SessionPhase.Rewinding(task, change transform phase)
        | SessionPhase.Deleting(task, phase) -> SessionPhase.Deleting(task, change transform phase)
        | phase ->
            match transform (activity phase) with
            | step, suspended, Some signal -> SessionPhase.Publishing(signal, step, suspended)
            | Some step, suspended, None -> SessionPhase.Stepping(step, suspended)
            | None, Some suspended, None -> SessionPhase.Suspended suspended
            | None, None, None -> SessionPhase.Idle

    let step phase = let step, _, _ = activity phase in step

    let suspended phase =
        let _, suspended, _ = activity phase in suspended

    let publication phase =
        let _, _, publication = activity phase in publication

    let isIdle =
        function
        | SessionPhase.Idle -> true
        | _ -> false

    let isLifecycle =
        function
        | SessionPhase.Rewinding _
        | SessionPhase.Deleting _ -> true
        | _ -> false

[<RequireQualifiedAccess>]
type internal InstructionSnapshot =
    | PreparedLength of int
    | Rendered of string

[<RequireQualifiedAccess>]
type internal TokenCostDetail =
    | Content
    | ReportedInput of int64
    | ClearableResult of adjustment: int64

type internal MessageTokenCost =
    {
        tokens: int64
        detail: TokenCostDetail
    }

type internal PathTokenCosts =
    {
        tokens: int64
        // Reported input covers the prefix before the assistant turn.
        anchors: Map<MessageId, int64 * int64>
        resultAdjustments: Map<MessageId, int64>
    }

type internal CachedObservation =
    {
        metadata: AttachedObservation
        firstUserParts: (MessageId * Part list option) option
        attached: PathTokenCosts
        microcompacted: (Microcompaction * int64) option
        queued: Map<MessageId, MessageTokenCost>
        lastUsed: int64
    }

[<NoEquality; NoComparison>]
type private SessionLive =
    {
        instructions: (InstructionKey * InstructionSnapshot) option
        observation: CachedObservation option
        observationTicket: obj option
        phase: SessionPhase
        activeTurn: ActiveTurn option
        preferOrdinary: bool
        toolStep: (Map<string, ToolAdapter> * TaskCompletionSource<unit> * (Set<string> -> Set<string>) option) option
        workers: Map<int64, Task>
        context: ContextView
        stopBlocks: int
        turnSteps: int
        toolFailures: int
    }

[<NoEquality; NoComparison>]
type private TaskLive =
    {
        slot: TaskSlot option
        adapter: (ToolSpec * Task) option
        prompt: TaskCompletionSource<unit> option
    }

/// Compound Store and scheduling operations enter the lifecycle boundary before the operation gate.
/// The channel reader only changes in-memory state and never acquires either gate.
/// Owns Session phases, task delivery, and the admission boundary for compound store changes.
type internal SessionCoordinator(publish: Event -> unit) =
    let gate = Lock()
    let closing = Lock()
    let owner = ScheduleOwner()
    let sessions = Dictionary<SessionId, SessionLive>()
    let tasks = Dictionary<TaskId, TaskLive>()
    let mutable stopped = false
    let mutable sealedAdmission = 0
    let mutable stepping = 0
    let mutable workerRevision = 0L
    let events = ResizeArray<Event>()
    let lifecycleEvents = ResizeArray<Event>()

    let newSignal () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable stepsIdle =
        let signal = newSignal ()
        signal.SetResult()
        signal

    let emptySession =
        {
            instructions = None
            observation = None
            observationTicket = None
            phase = SessionPhase.Idle
            activeTurn = None
            preferOrdinary = false
            toolStep = None
            workers = Map.empty
            context = ContextView.Full None
            stopBlocks = 0
            turnSteps = 0
            toolFailures = 0
        }

    let emptyTask =
        {
            slot = None
            adapter = None
            prompt = None
        }

    let live id =
        match sessions.TryGetValue id with
        | true, state -> state
        | _ -> emptySession

    let taskLive id =
        match tasks.TryGetValue id with
        | true, state -> state
        | _ -> emptyTask

    let editTask id update =
        let next = update (taskLive id)

        if next.slot.IsNone && next.adapter.IsNone && next.prompt.IsNone then
            tasks.Remove id |> ignore
        else
            tasks[id] <- next

    let replace id current next =
        match SessionPhase.step current.phase, SessionPhase.step next.phase with
        | None, Some _ ->
            if stepping = 0 then
                stepsIdle <- newSignal ()

            stepping <- stepping + 1
        | Some _, None ->
            stepping <- stepping - 1

            if stepping = 0 then
                stepsIdle.SetResult()
        | _ -> ()

        if
            SessionPhase.isIdle next.phase
            && next.activeTurn.IsNone
            && not next.preferOrdinary
            && next.instructions.IsNone
            && next.observation.IsNone
            && next.observationTicket.IsNone
            && next.toolStep.IsNone
            && next.workers.IsEmpty
            && next.stopBlocks = 0
            && next.turnSteps = 0
            && next.toolFailures = 0
            && (match next.context with
                | ContextView.Full None -> true
                | _ -> false)
        then
            sessions.Remove id |> ignore
        else
            sessions[id] <- next

    let edit id update =
        let current = live id
        replace id current (update current)

    let changePhase id change =
        edit id (fun state ->
            { state with
                phase = SessionPhase.change change state.phase
            })

    let changeStep id change =
        changePhase id (fun (step, suspension, publication) -> change step, suspension, publication)

    let startStep = { cancellation = None; rerun = false }

    let forSessions project =
        sessions
        |> Seq.choose (fun (KeyValue(id, state)) -> project id state)
        |> Seq.toArray

    let mutable checkoutReservations = 0
    let mutable budgetRevision = 0L
    let charges = Dictionary<SessionId, RootCharges>()

    let chargeSignal () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let dispatchAfter (mutex: Lock) (events: ResizeArray<Event>) action =
        let outcome, queued =
            Galatea.Sync.withLock mutex (fun () ->
                let outcome =
                    try
                        Ok(action ())
                    // boundary: Committed events still dispatch if a later transition fails.
                    with error ->
                        Error(ExceptionDispatchInfo.Capture error)

                let queued = events.ToArray()
                events.Clear()
                outcome, queued)

        let mutable failure =
            match outcome with
            | Ok _ -> None
            | Error failure -> Some failure

        for event in queued do
            try
                publish event
            // boundary: Keep dispatching committed events and propagate the first failure.
            with error ->
                if failure.IsNone then
                    failure <- Some(ExceptionDispatchInfo.Capture error)

        failure |> Option.iter _.Throw()

        match outcome with
        | Ok value -> value
        | Error error ->
            error.Throw()
            Unchecked.defaultof<_>

    let run action =
        if gate.IsHeldByCurrentThread then
            action ()
        elif closing.IsHeldByCurrentThread then
            Galatea.Sync.withLock gate action
        else
            dispatchAfter gate events action

    let close action =
        if closing.IsHeldByCurrentThread then
            action ()
        else
            if gate.IsHeldByCurrentThread then
                invalidOp "Lock order violation: Close cannot be entered while Run gate is held."

            dispatchAfter closing lifecycleEvents action

    let admit enter refused action =
        if Volatile.Read(&sealedAdmission) = 0 then
            enter (fun () ->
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

    member _.Admit(refused, action) = admit run refused action

    member _.AdmitLifecycle(refused, action) = admit close refused action

    member _.AdmitLifecycle(action) =
        admit close (Error "The host is stopping.") action

    member this.Admit(action) =
        this.Admit(Error "The host is stopping.", action)

    member this.RequireAdmission(action) =
        this.Admit(None, fun () -> Some(action ()))
        |> Option.defaultWith (fun () -> raise (ObjectDisposedException("Host", "The host is stopping.")))

    member _.Owner = owner

    member this.ReserveCheckout(store: Store, limit) =
        this.Run(fun () ->
            match limit with
            | Some maximum when store.ActiveWorktreeCount() + checkoutReservations >= maximum ->
                Error(StoreWorktrees.activeLimitError maximum)
            | _ ->
                checkoutReservations <- checkoutReservations + 1
                let mutable reserved = true

                let release () =
                    if reserved then
                        reserved <- false
                        checkoutReservations <- checkoutReservations - 1

                let register (tree, now) =
                    this.Run(fun () ->
                        if not reserved then
                            Error "The worktree checkout slot has already been released."
                        else
                            store.ReserveWorktree(tree, now) |> Result.map release)

                Ok(new WorktreeCheckout(register, fun () -> this.Run release)))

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


    member this.Track(id, running: Task, ?taskId: TaskId) =
        let drained = newSignal ()

        let key =
            owner.ReadOrChange(fun () ->
                workerRevision <- workerRevision + 1L

                edit id (fun state ->
                    { state with
                        workers = state.workers.Add(workerRevision, drained.Task)
                    })

                workerRevision)

        running.ContinueWith(
            (fun (completed: Task) ->
                try
                    if completed.IsFaulted then
                        let cause = (nonNull completed.Exception).GetBaseException()

                        let message =
                            match taskId with
                            | Some(TaskId task) -> $"Tool task %s{task} failed during completion: %s{cause.Message}"
                            | None -> cause.Message

                        try
                            this.Publish(Event.SessionFault(id, message))
                        // boundary: A broken fault subscriber cannot report its own failure through the same channel.
                        with failure ->
                            Diagnostics.Trace.TraceError(
                                $"Session fault publication failed: {failure}. Original fault: {cause}"
                            )
                finally
                    owner.Settle(fun () ->
                        edit id (fun state ->
                            { state with
                                workers = state.workers.Remove key
                            })

                        drained.SetResult())),
            TaskScheduler.Default
        )
        |> ignore

    member _.HasPendingWork(session: SessionId) =
        owner.ReadOrChange(fun () -> not (live session).workers.IsEmpty)

    member _.PendingWorkSnapshot(?sessions: SessionId list) =
        owner.ReadOrChange(fun () ->
            match sessions with
            | None ->
                [|
                    for state in forSessions (fun _ state -> Some state) do
                        yield! state.workers.Values

                        match state.phase with
                        | SessionPhase.Rewinding(task, _)
                        | SessionPhase.Deleting(task, _) -> yield task
                        | _ -> ()
                |]
                |> Array.distinct
            | Some ids ->
                [|
                    for id in ids do
                        yield! (live id).workers.Values
                |])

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

    member _.Run<'T>(action: unit -> 'T) : 'T = run action
    member _.Close<'T>(action: unit -> 'T) : 'T = close action

    member _.Publish(event) =
        if closing.IsHeldByCurrentThread then
            lifecycleEvents.Add event
        elif gate.IsHeldByCurrentThread then
            events.Add event
        else
            publish event

    member _.StepsIdle = owner.ReadOrChange(fun () -> stepsIdle)

    member _.Stepping =
        owner.ReadOrChange(fun () ->
            forSessions (fun id state ->
                if (SessionPhase.step state.phase).IsSome then
                    Some id
                else
                    None)
            |> Set.ofArray)

    member _.IsStepping(id) =
        owner.ReadOrChange(fun () -> (SessionPhase.step (live id).phase).IsSome)

    member _.IsIdle(id) =
        owner.ReadOrChange(fun () ->
            let state = live id
            SessionPhase.isIdle state.phase && state.activeTurn.IsNone)

    member _.IsBusy =
        owner.ReadOrChange(fun () ->
            sessions.Values
            |> Seq.exists (fun state ->
                not (SessionPhase.isIdle state.phase)
                || not state.workers.IsEmpty
                || state.activeTurn.IsSome))

    member _.TryStart(id, rerun) =
        owner.ReadOrChange(fun () ->
            let phase = (live id).phase

            if SessionPhase.isLifecycle phase then
                false
            else
                match SessionPhase.step phase with
                | Some step ->
                    if rerun then
                        changeStep id (fun _ -> Some { step with rerun = true })

                    false
                | None ->
                    changeStep id (fun _ -> Some startStep)
                    true)

    member _.EndStep(id, open_, more) =
        owner.Settle(fun () ->
            let state = live id

            let again =
                open_
                && not (SessionPhase.isLifecycle state.phase)
                && (more || SessionPhase.step state.phase |> Option.exists _.rerun)

            changeStep id (fun _ -> if again then Some startStep else None)

            if not again then
                edit id (fun state -> { state with turnSteps = 0 })

            again)

    member _.InstallStepCancellation(id, token) =
        owner.ReadOrChange(fun () -> changeStep id (Option.map (fun step -> { step with cancellation = Some token })))

    member _.StepCancellation(id) =
        owner.ReadOrChange(fun () -> SessionPhase.step (live id).phase |> Option.bind _.cancellation)

    member _.ClearRerun(id) =
        owner.ReadOrChange(fun () -> changeStep id (Option.map (fun step -> { step with rerun = false })))

    member _.InterruptStep(id) =
        owner.Settle(fun () ->
            changeStep id (Option.map (fun step -> { step with rerun = false }))
            edit id (fun state -> { state with stopBlocks = 0 }))

    member _.BeginInterrupt(id, receipt) =
        owner.Settle(fun () ->
            let state = live id

            let scope =
                match receipt, state.activeTurn with
                | None, _ -> Some InterruptScope.Session
                | Some input, Some(ActiveTurn.Client turn) when turn.receipt = input -> Some InterruptScope.Receipt
                | Some input, Some(ActiveTurn.Group turn) when turn.wake.inputId = input -> Some InterruptScope.Receipt
                | _ -> None

            scope
            |> Option.map (fun scope ->
                match state.activeTurn with
                | Some(ActiveTurn.Client turn) when turn.interrupt <> Some InterruptScope.Session ->
                    edit id (fun state ->
                        { state with
                            activeTurn = Some(ActiveTurn.Client { turn with interrupt = Some scope })
                        })
                | _ -> ()

                if scope = InterruptScope.Session then
                    changeStep id (Option.map (fun step -> { step with rerun = false }))
                    edit id (fun state -> { state with stopBlocks = 0 })

                SessionPhase.step state.phase |> Option.bind _.cancellation))

    member _.BeginPublication(id, signal) =
        owner.Settle(fun () ->
            changePhase id (fun (step, suspended, _) ->
                step |> Option.map (fun step -> { step with cancellation = None }), suspended, Some signal))

    member _.EndPublication(id) =
        owner.Settle(fun () ->
            SessionPhase.publication (live id).phase
            |> Option.iter (fun signal ->
                changePhase id (fun (step, suspended, _) -> step, suspended, None)
                signal.SetResult()))

    member _.Publication(id) =
        owner.ReadOrChange(fun () -> SessionPhase.publication (live id).phase)

    member _.Publications() =
        owner.ReadOrChange(fun () -> forSessions (fun _ state -> SessionPhase.publication state.phase))

    member _.Suspend(id, turn) =
        owner.ReadOrChange(fun () -> changePhase id (fun (step, _, publication) -> step, Some turn, publication))

    member _.Suspension(id) =
        owner.ReadOrChange(fun () -> SessionPhase.suspended (live id).phase)

    member _.HasSuspendedTurn(id) =
        owner.ReadOrChange(fun () -> (SessionPhase.suspended (live id).phase).IsSome)

    member _.InterruptSuspended(id) =
        owner.Settle(fun () ->
            SessionPhase.suspended (live id).phase
            |> Option.map (fun turn ->
                changePhase id (fun (step, _, publication) ->
                    step, Some { turn with interrupted = true }, publication)

                turn.replies))

    member _.FinishSuspension(id) =
        owner.Settle(fun () ->
            SessionPhase.suspended (live id).phase
            |> Option.iter (fun turn ->
                changePhase id (fun (step, _, publication) -> step, None, publication)
                turn.settled.TrySetResult() |> ignore))

    member _.Suspensions() =
        owner.ReadOrChange(fun () ->
            forSessions (fun id state -> SessionPhase.suspended state.phase |> Option.map (fun turn -> id, turn)))

    member _.BeginToolStep(id, adapters, signal) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    toolStep = Some(adapters, signal, None)
                }))

    member _.EndToolStep(id) =
        owner.Settle(fun () ->
            let change = (live id).toolStep |> Option.bind (fun (_, _, change) -> change)
            edit id (fun state -> { state with toolStep = None })
            change)

    member _.DeferToolChange(id, change) =
        owner.ReadOrChange(fun () ->
            match (live id).toolStep with
            | Some(adapters, signal, prior) ->
                let change = defaultArg prior Operators.id >> change

                edit id (fun state ->
                    { state with
                        toolStep = Some(adapters, signal, Some change)
                    })

                true
            | None -> false)

    member _.ToolStepValues() =
        owner.ReadOrChange(fun () ->
            forSessions (fun _ state -> state.toolStep |> Option.map (fun (adapters, signal, _) -> adapters, signal)))

    member _.TrackAdapterTask(id, value) =
        owner.ReadOrChange(fun () -> editTask id (fun state -> { state with adapter = Some value }))

    member _.FinishAdapterTask(id) =
        owner.Settle(fun () -> editTask id (fun state -> { state with adapter = None }))

    member _.AdapterTaskValues() =
        owner.ReadOrChange(fun () -> tasks.Values |> Seq.choose _.adapter |> Seq.toArray)

    member _.PromptNotification(id) =
        owner.ReadOrChange(fun () -> (taskLive id).prompt)

    member _.BeginPromptNotification(id, signal) =
        owner.ReadOrChange(fun () -> editTask id (fun task -> { task with prompt = Some signal }))

    member _.FinishPromptNotification(id) =
        owner.Settle(fun () -> editTask id (fun task -> { task with prompt = None }))

    member _.HasClientTurn(id) =
        owner.ReadOrChange(fun () ->
            match (live id).activeTurn with
            | Some(ActiveTurn.Client _) -> true
            | _ -> false)

    member _.StartClientTurn(id, receipt) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    activeTurn = Some(ActiveTurn.Client { receipt = receipt; interrupt = None })
                    stopBlocks = 0
                }))

    member _.ReleaseClientTurn(id) =
        owner.Settle(fun () ->
            match (live id).activeTurn with
            | Some(ActiveTurn.Client turn) ->
                edit id (fun state -> { state with activeTurn = None })
                Some turn
            | _ -> None)

    member _.HasTurn(id) =
        owner.ReadOrChange(fun () -> (live id).activeTurn.IsSome)

    member _.GroupTurn(id) =
        owner.ReadOrChange(fun () ->
            match (live id).activeTurn with
            | Some(ActiveTurn.Group turn) -> Some turn
            | _ -> None)

    member _.SetGroupTurn(id, turn) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    activeTurn = Some(ActiveTurn.Group turn)
                }))

    member _.ReleaseGroupTurn(id) =
        owner.Settle(fun () ->
            match (live id).activeTurn with
            | Some(ActiveTurn.Group turn) ->
                edit id (fun state -> { state with activeTurn = None })
                Some turn
            | _ -> None)

    member _.GroupTurns() =
        owner.ReadOrChange(fun () ->
            forSessions (fun id state ->
                match state.activeTurn with
                | Some(ActiveTurn.Group turn) -> Some(id, turn)
                | _ -> None))

    member _.PrefersOrdinary(id) =
        owner.ReadOrChange(fun () -> (live id).preferOrdinary)

    member _.PreferOrdinary(id, preference) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    preferOrdinary = preference
                }))

    member _.BeginLifecycle(ids, completion: Task, rewind) =
        owner.Settle(fun () ->
            for id in ids do
                edit id (fun state ->
                    { state with
                        phase =
                            if rewind then
                                SessionPhase.Rewinding(completion, state.phase)
                            else
                                SessionPhase.Deleting(completion, state.phase)
                    }))

    member _.EndLifecycle(ids, completion: TaskCompletionSource) =
        owner.Settle(fun () ->
            for id in ids do
                edit id (fun state ->
                    match state.phase with
                    | SessionPhase.Rewinding(task, phase)
                    | SessionPhase.Deleting(task, phase) when Object.ReferenceEquals(task, completion.Task) ->
                        { state with phase = phase }
                    | _ -> state)

            completion.SetResult())

    member _.RewindCompletion(id) =
        owner.ReadOrChange(fun () ->
            match (live id).phase with
            | SessionPhase.Rewinding(task, _) -> Some task
            | _ -> None)

    member _.IsDeleting(id) =
        owner.ReadOrChange(fun () ->
            match (live id).phase with
            | SessionPhase.Deleting _ -> true
            | _ -> false)

    member _.ContextView(id) =
        owner.ReadOrChange(fun () -> (live id).context)

    member _.SetMicrocompaction(id, plan) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    context = ContextView.Microcompacted plan
                }))

    member _.RecordReportedInput(id, message) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                match state.context with
                | ContextView.Microcompacted _ -> state
                | ContextView.Full _ ->
                    { state with
                        context = ContextView.Full(Some message)
                    }))

    member _.InvalidateBinding(id, ?refreshInstructions) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                let instructions =
                    if defaultArg refreshInstructions false then
                        None
                    else
                        state.instructions

                let context =
                    match state.context with
                    | ContextView.Microcompacted _ -> state.context
                    | ContextView.Full _ -> ContextView.Full None

                { state with
                    instructions = instructions
                    context = context
                }))

    member _.ClearContext(id) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                let instructions =
                    state.instructions
                    |> Option.map (function
                        | key, InstructionSnapshot.Rendered rendered ->
                            key, InstructionSnapshot.PreparedLength rendered.Length
                        | other -> other)

                { state with
                    instructions = instructions
                    observation = None
                    observationTicket = None
                    context = ContextView.Full None
                }))

    member _.ClearSessionProgress(id) =
        owner.Settle(fun () ->
            edit id (fun state ->
                { state with
                    instructions = None
                    observation = None
                    observationTicket = None
                    context = ContextView.Full None
                    stopBlocks = 0
                    turnSteps = 0
                    toolFailures = 0
                }))

    member _.Instructions(id, key) =
        owner.ReadOrChange(fun () ->
            (live id).instructions
            |> Option.bind (fun (prior, snapshot) -> if key = prior then Some snapshot else None))

    member _.CacheInstructions(id, key, snapshot) =
        owner.ReadOrChange(fun () ->
            if (live id).instructions.IsNone then
                let cached =
                    forSessions (fun id state ->
                        if state.instructions.IsSome then
                            Some(id, state.phase)
                        else
                            None)

                if cached.Length >= 256 then
                    for id, phase in cached do
                        if (SessionPhase.step phase).IsNone then
                            edit id (fun state -> { state with instructions = None })

            edit id (fun state ->
                { state with
                    instructions = Some(key, snapshot)
                }))

    member _.Observation(id) =
        owner.ReadOrChange(fun () -> (live id).observation)

    member _.InvalidateObservation(id) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    observation = None
                    observationTicket = None
                }))

    member _.BeginObservation(id) =
        owner.ReadOrChange(fun () ->
            let ticket = obj ()

            edit id (fun state ->
                { state with
                    observationTicket = Some ticket
                })

            ticket)

    member _.CompleteObservation(id, ticket, entry) =
        owner.ReadOrChange(fun () ->
            let current = live id

            if
                current.observationTicket
                |> Option.exists (fun latest -> Object.ReferenceEquals(latest, ticket))
            then
                let next = entry |> Option.orElse current.observation

                if current.observation.IsNone && next.IsSome then
                    let cached =
                        forSessions (fun id state ->
                            state.observation |> Option.map (fun observation -> id, observation.lastUsed))

                    if cached.Length >= 256 then
                        let oldest, _ = Array.minBy snd cached
                        edit oldest (fun state -> { state with observation = None })

                edit id (fun state ->
                    { state with
                        observation = next
                        observationTicket = None
                    }))

    member _.CachedObservationCount =
        owner.ReadOrChange(fun () ->
            sessions.Values
            |> Seq.sumBy (fun state -> if state.observation.IsSome then 1 else 0))

    member _.StopBlocks(id) =
        owner.ReadOrChange(fun () -> (live id).stopBlocks)

    member _.IncrementStopBlocks(id) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    stopBlocks = state.stopBlocks + 1
                }))

    member _.ResetStopBlocks(id) =
        owner.ReadOrChange(fun () -> edit id (fun state -> { state with stopBlocks = 0 }))

    member _.ModelStepped(id) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    turnSteps = state.turnSteps + 1
                }))

    member _.Metrics(id) =
        owner.ReadOrChange(fun () -> let state = live id in state.turnSteps, state.toolFailures)

    member _.RecordToolOutcome(id, outcome) =
        owner.Settle(fun () ->
            match outcome with
            | Outcome.Returned _ -> edit id (fun state -> { state with toolFailures = 0 })
            | Outcome.Failed _
            | Outcome.Unknown _ ->
                edit id (fun state ->
                    { state with
                        toolFailures = state.toolFailures + 1
                    })
            | Outcome.Cancelled
            | Outcome.Denied _ -> ())

    member _.StartTask(id, background) =
        owner.ReadOrChange(fun () ->
            editTask id (fun state ->
                { state with
                    slot = Some(if background then Background else WaitingInline)
                }))

    member _.AbandonTask(id) =
        owner.Settle(fun () -> editTask id (fun state -> { state with slot = None }))

    member _.FinishTask(id, outcome) =
        owner.Settle(fun () ->
            match (taskLive id).slot with
            | Some Background ->
                editTask id (fun state -> { state with slot = None })
                Report.Notify outcome
            | Some WaitingInline ->
                editTask id (fun state ->
                    { state with
                        slot = Some(FinishedInline outcome)
                    })

                Report.None
            | Some(FinishedInline _) -> Report.None
            | None -> Report.Notify outcome)

    member _.EndInlineWait(id) =
        owner.Settle(fun () ->
            match (taskLive id).slot with
            | Some(FinishedInline outcome) ->
                editTask id (fun state -> { state with slot = None })
                Report.Inline outcome
            | Some WaitingInline ->
                editTask id (fun state -> { state with slot = Some Background })
                Report.Background
            | Some Background -> Report.Background
            | None -> Report.None)
