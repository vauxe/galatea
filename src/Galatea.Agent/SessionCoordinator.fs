namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

type internal YieldSignal(lastOrdered: string option) =
    let mutable requested = 0
    member _.Request() = Volatile.Write(&requested, 1)
    member _.IsRequested = Volatile.Read(&requested) <> 0
    member _.IsLastOrdered call = lastOrdered = Some call

[<RequireQualifiedAccess>]
type internal ReviewedTarget =
    | Other of Target
    | Edit of path: string * revision: EditRevision * settings: Settings * rules: Rules

    member this.Target =
        match this with
        | ReviewedTarget.Other target -> target
        | ReviewedTarget.Edit(path, _, _, _) -> Target.Path path

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal CallReply =
    | Settled of BatchReply
    | Waiting of TaskId * reviewedTarget: ReviewedTarget * adapter: ToolAdapter option

[<NoEquality; NoComparison>]
type internal SuspendedTurn =
    {
        replies: (string * CallReply) list
        offeredTools: string list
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
        responseSchema: string option
        schemaCorrected: bool
    }

[<RequireQualifiedAccess>]
type internal GroupTurnPost =
    | Unposted
    | Published
    | Settled

type internal ActiveGroupTurn =
    { wake: GroupWake; post: GroupTurnPost }

[<RequireQualifiedAccess>]
type private ActiveTurn =
    | Client of ClientTurn
    | Group of ActiveGroupTurn

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal SessionLifecycle =
    | Rewinding of Task
    | Deleting of Task

    member this.Completion =
        match this with
        | SessionLifecycle.Rewinding completion
        | SessionLifecycle.Deleting completion -> completion

[<RequireQualifiedAccess>]
type internal InstructionSnapshot =
    | Deferred
    | PreparedLength of int
    | Rendered of string

[<RequireQualifiedAccess>]
type private TurnMode =
    | Interactive
    | NonInteractive of instructions: (InstructionKey * InstructionSnapshot) option

[<NoEquality; NoComparison>]
type private Step =
    {
        cancellation: OperationCancellation option
        rerun: bool
        mode: TurnMode
    }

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
        step: Step option
        suspension: SuspendedTurn option
        publication: TaskCompletionSource<unit> option
        lifecycle: SessionLifecycle option
        activeTurn: ActiveTurn option
        preferOrdinary: bool
        toolStep: (Map<string, ToolAdapter> * TaskCompletionSource<unit> * (Set<string> -> Set<string>) option) option
        workers: ImmutableHashSet<Task>
        context: ContextView
        stopBlocks: int
        turnSteps: int
        toolFailures: int
    }

/// The inline waiter and the finishing worker can reach a task in either order.
[<RequireQualifiedAccess>]
type private InlineReply =
    | Waiting
    | Finished of Outcome

[<NoEquality; NoComparison>]
type private TaskLive =
    {
        inlineReply: InlineReply option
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
    /// Publications and deferred actions queued while the gate or the lifecycle lock is held.
    let pending = ResizeArray<unit -> unit>()
    let lifecyclePending = ResizeArray<unit -> unit>()

    let emptySession =
        {
            instructions = None
            observation = None
            observationTicket = None
            step = None
            suspension = None
            publication = None
            lifecycle = None
            activeTurn = None
            preferOrdinary = false
            toolStep = None
            workers = ImmutableHashSet<Task>.Empty
            context = ContextView.Full None
            stopBlocks = 0
            turnSteps = 0
            toolFailures = 0
        }

    let emptyTask =
        {
            inlineReply = None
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

        if next.inlineReply.IsNone && next.adapter.IsNone && next.prompt.IsNone then
            tasks.Remove id |> ignore
        else
            tasks[id] <- next

    let idle (state: SessionLive) =
        state.step.IsNone
        && state.suspension.IsNone
        && state.publication.IsNone
        && state.lifecycle.IsNone

    let replace id next =
        if
            idle next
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

    let edit id update = replace id (update (live id))

    let changeStep id change =
        edit id (fun state -> { state with step = change state.step })

    let startStep =
        {
            cancellation = None
            rerun = false
            mode = TurnMode.Interactive
        }

    let withoutAnchor =
        function
        | ContextView.Full _ -> ContextView.Full None
        | ContextView.Microcompacted _ as view -> view

    let activateNonInteractive id =
        edit id (fun state ->
            match state.step with
            | Some({ mode = TurnMode.Interactive } as step) ->
                { state with
                    step =
                        Some
                            { step with
                                mode = TurnMode.NonInteractive None
                            }
                    context = withoutAnchor state.context
                }
            | Some { mode = TurnMode.NonInteractive _ } -> state
            | None -> invalidOp "Non-interactive input requires an active step.")

    let nonInteractive state =
        match state.step with
        | Some { mode = TurnMode.NonInteractive _ } -> true
        | Some { mode = TurnMode.Interactive }
        | None -> false

    // A binding refresh or full compaction also retires the current turn's rendered prefix.
    let clearTemporaryInstructions state =
        match state.step with
        | Some({
                   mode = TurnMode.NonInteractive(Some _)
               } as step) ->
            { state with
                step =
                    Some
                        { step with
                            mode = TurnMode.NonInteractive None
                        }
            }
        | _ -> state

    let tryStart id rerun =
        let state = live id

        match state.lifecycle, state.step with
        | Some _, _ -> false
        | None, Some step ->
            if rerun then
                replace
                    id
                    { state with
                        step = Some { step with rerun = true }
                    }

            false
        | None, None ->
            replace id { state with step = Some startStep }
            true

    let interruptStep state =
        { state with
            step = state.step |> Option.map (fun step -> { step with rerun = false })
            stopBlocks = 0
        }

    let clientTurn state =
        match state.activeTurn with
        | Some(ActiveTurn.Client turn) -> Some turn
        | _ -> None

    let clearProgress state =
        { state with
            instructions = None
            observation = None
            observationTicket = None
            context = ContextView.Full None
            stopBlocks = 0
            turnSteps = 0
            toolFailures = 0
        }

    let forSessions project =
        sessions
        |> Seq.choose (fun (KeyValue(id, state)) -> project id state)
        |> Seq.toArray

    let mutable budgetRevision = 0L
    let charges = Dictionary<SessionId, RootCharges>()

    let dispatchAfter (mutex: Lock) (queue: ResizeArray<unit -> unit>) action =
        let outcome, queued =
            Galatea.Sync.withLock mutex (fun () ->
                let outcome =
                    try
                        Ok(action ())
                    // boundary: Committed events still dispatch if a later transition fails.
                    with error ->
                        Error(ExceptionDispatchInfo.Capture error)

                let queued = queue.ToArray()
                queue.Clear()
                outcome, queued)

        let mutable failure =
            match outcome with
            | Ok _ -> None
            | Error failure -> Some failure

        for queuedAction in queued do
            try
                queuedAction ()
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
            dispatchAfter gate pending action

    let close action =
        if closing.IsHeldByCurrentThread then
            action ()
        else
            if gate.IsHeldByCurrentThread then
                invalidOp "Lock order violation: Close cannot be entered while Run gate is held."

            dispatchAfter closing lifecyclePending action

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

    member _.BudgetChanged(root) =
        owner.Settle(fun () ->
            budgetRevision <- budgetRevision + 1L

            match charges.TryGetValue root with
            | true, entry ->
                charges[root] <-
                    { entry with
                        released = TaskSignal.create ()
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
                                                released = TaskSignal.create ()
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
                            retryOverride = None
                            retryAfter = None
                        }
            | Ok lease ->
                use _lease = lease
                let! result = invoke ()
                result |> Result.iter (fun turn -> store.AddSpend(id, turn.usage))
                return result
        }


    member this.Track(id, running: Task, ?taskId: TaskId) =
        let drained = TaskSignal.create<unit>()

        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    workers = state.workers.Add drained.Task
                }))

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
                                workers = state.workers.Remove drained.Task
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
                        yield! state.workers

                        for lifecycle in Option.toList state.lifecycle do
                            yield lifecycle.Completion
                |]
                |> Array.distinct
            | Some ids ->
                [|
                    for id in ids do
                        yield! (live id).workers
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

    /// Runs `action` after the events queued by the current gate or lifecycle operation dispatch,
    /// or immediately when neither is held.
    member _.Defer(action: unit -> unit) =
        if closing.IsHeldByCurrentThread then
            lifecyclePending.Add action
        elif gate.IsHeldByCurrentThread then
            pending.Add action
        else
            action ()

    member this.Publish(event) = this.Defer(fun () -> publish event)

    member _.Stepping =
        owner.ReadOrChange(fun () ->
            forSessions (fun id state -> if state.step.IsSome then Some id else None)
            |> Set.ofArray)

    member _.IsStepping(id) =
        owner.ReadOrChange(fun () -> (live id).step.IsSome)

    member _.IsIdle(id) =
        owner.ReadOrChange(fun () ->
            let state = live id
            idle state && state.activeTurn.IsNone)

    member _.IsBusy =
        owner.ReadOrChange(fun () ->
            sessions.Values
            |> Seq.exists (fun state -> not (idle state) || not state.workers.IsEmpty || state.activeTurn.IsSome))

    member _.TryStart(id, rerun) =
        owner.ReadOrChange(fun () -> tryStart id rerun)

    member _.EndStep(id, open_, more) =
        owner.Settle(fun () ->
            let state = live id

            let again =
                open_ && state.lifecycle.IsNone && (more || state.step |> Option.exists _.rerun)

            replace
                id
                { state with
                    step = if again then Some startStep else None
                    context =
                        if nonInteractive state then
                            withoutAnchor state.context
                        else
                            state.context
                    turnSteps = if again then state.turnSteps else 0
                }

            again)

    member _.InstallStepCancellation(id, token) =
        owner.ReadOrChange(fun () -> changeStep id (Option.map (fun step -> { step with cancellation = Some token })))

    member _.StepCancellation(id) =
        owner.ReadOrChange(fun () -> (live id).step |> Option.bind _.cancellation)

    member _.ClearRerun(id) =
        owner.ReadOrChange(fun () -> changeStep id (Option.map (fun step -> { step with rerun = false })))

    member _.InterruptStep(id) =
        owner.Settle(fun () -> edit id interruptStep)

    member _.StopClosed(id) =
        owner.Settle(fun () ->
            let state = live id
            let released = if state.step.IsNone then clientTurn state else None
            let activeTurn = if released.IsSome then None else state.activeTurn

            replace
                id
                { interruptStep state with
                    activeTurn = activeTurn
                }

            state.step |> Option.bind _.cancellation, released)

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
                let next =
                    match state.activeTurn with
                    | Some(ActiveTurn.Client turn) when turn.interrupt <> Some InterruptScope.Session ->
                        { state with
                            activeTurn = Some(ActiveTurn.Client { turn with interrupt = Some scope })
                        }
                    | _ -> state

                let next =
                    if scope = InterruptScope.Session then
                        interruptStep next
                    else
                        next

                replace id next
                state.step |> Option.bind _.cancellation))

    member _.BeginPublication(id, signal) =
        owner.Settle(fun () ->
            edit id (fun state ->
                { state with
                    step = state.step |> Option.map (fun step -> { step with cancellation = None })
                    publication = Some signal
                }))

    member _.EndPublication(id) =
        owner.Settle(fun () ->
            (live id).publication
            |> Option.iter (fun signal ->
                edit id (fun state -> { state with publication = None })
                signal.SetResult()))

    member _.Publication(id) =
        owner.ReadOrChange(fun () -> (live id).publication)

    member _.Suspend(id, turn) =
        owner.ReadOrChange(fun () -> edit id (fun state -> { state with suspension = Some turn }))

    member _.Suspension(id) =
        owner.ReadOrChange(fun () -> (live id).suspension)

    member _.HasSuspendedTurn(id) =
        owner.ReadOrChange(fun () -> (live id).suspension.IsSome)

    member _.InterruptSuspended(id) =
        owner.Settle(fun () ->
            (live id).suspension
            |> Option.map (fun turn ->
                edit id (fun state ->
                    { state with
                        suspension = Some { turn with interrupted = true }
                    })

                turn.replies))

    member _.FinishSuspension(id) =
        owner.Settle(fun () ->
            (live id).suspension
            |> Option.iter (fun turn ->
                edit id (fun state -> { state with suspension = None })
                turn.settled.TrySetResult() |> ignore))

    member _.Suspensions() =
        owner.ReadOrChange(fun () ->
            forSessions (fun id state -> state.suspension |> Option.map (fun turn -> id, turn)))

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

    member _.ClientTurn(id) =
        owner.ReadOrChange(fun () -> live id |> clientTurn)

    member _.HasClientTurn(id) =
        owner.ReadOrChange(fun () -> (live id |> clientTurn).IsSome)

    member _.NonInteractive(id) =
        owner.ReadOrChange(fun () -> nonInteractive (live id))

    member _.ActivateNonInteractive(id) =
        owner.ReadOrChange(fun () -> activateNonInteractive id)

    member _.ResponseSchema(id) =
        owner.ReadOrChange(fun () -> live id |> clientTurn |> Option.bind _.responseSchema)

    member _.TryCorrectSchema(id) =
        owner.ReadOrChange(fun () ->
            let state = live id

            match clientTurn state with
            | Some turn when not turn.schemaCorrected && turn.interrupt.IsNone ->
                replace
                    id
                    { state with
                        activeTurn = Some(ActiveTurn.Client { turn with schemaCorrected = true })
                    }

                true
            | _ -> false)

    member _.StartClientTurn(id, receipt, responseSchema, nonInteractive) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    activeTurn =
                        Some(
                            ActiveTurn.Client
                                {
                                    receipt = receipt
                                    interrupt = None
                                    responseSchema = responseSchema
                                    schemaCorrected = false
                                }
                        )
                    stopBlocks = 0
                })

            tryStart id true |> ignore

            if nonInteractive then
                activateNonInteractive id)

    member _.ReleaseClientTurn(id) =
        owner.Settle(fun () ->
            live id
            |> clientTurn
            |> Option.map (fun turn ->
                edit id (fun state -> { state with activeTurn = None })
                turn))

    member _.HasTurn(id) =
        owner.ReadOrChange(fun () -> (live id).activeTurn.IsSome)

    member _.GroupTurn(id) =
        owner.ReadOrChange(fun () ->
            match (live id).activeTurn with
            | Some(ActiveTurn.Group turn) -> Some turn
            | _ -> None)

    member _.StartGroupTurn(id, wake) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    activeTurn =
                        Some(
                            ActiveTurn.Group
                                {
                                    wake = wake
                                    post = GroupTurnPost.Unposted
                                }
                        )
                    preferOrdinary = true
                }))

    member _.SetGroupPost(id, post) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                match state.activeTurn with
                | Some(ActiveTurn.Group turn) ->
                    { state with
                        activeTurn = Some(ActiveTurn.Group { turn with post = post })
                    }
                | _ -> state))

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

    /// The host checks for overlapping reservations with the lifecycle gate held.
    member _.BeginLifecycle(ids, lifecycle) =
        owner.Settle(fun () ->
            for id in ids do
                edit id (fun state ->
                    { state with
                        lifecycle = Some lifecycle
                    }))

    member _.EndLifecycle(ids, completion: TaskCompletionSource) =
        owner.Settle(fun () ->
            for id in ids do
                edit id (fun state ->
                    match state.lifecycle with
                    | Some lifecycle when Object.ReferenceEquals(lifecycle.Completion, completion.Task) ->
                        { state with lifecycle = None }
                    | _ -> state)

            completion.SetResult())

    member _.RewindCompletion(id) =
        owner.ReadOrChange(fun () ->
            match (live id).lifecycle with
            | Some(SessionLifecycle.Rewinding task) -> Some task
            | _ -> None)

    member _.IsDeleting(id) =
        owner.ReadOrChange(fun () ->
            match (live id).lifecycle with
            | Some(SessionLifecycle.Deleting _) -> true
            | _ -> false)

    member _.ContextView(id, ?tools) =
        owner.ReadOrChange(fun () ->
            let state = live id

            match state.context, tools with
            | ContextView.Full(Some(_, previous)), Some offered when previous <> offered ->
                let view = ContextView.Full None
                replace id { state with context = view }
                view
            | _ -> state.context)

    member _.SetMicrocompaction(id, plan) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                { state with
                    context = ContextView.Microcompacted plan
                }))

    member _.RecordReportedInput(id, message, tools) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                match state.context with
                | ContextView.Microcompacted _ -> state
                | ContextView.Full _ ->
                    { state with
                        context = ContextView.Full(Some(message, tools))
                    }))

    member _.InvalidateBinding(id, ?refreshInstructions) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                let state =
                    { state with
                        context = withoutAnchor state.context
                    }

                if defaultArg refreshInstructions false then
                    clearTemporaryInstructions { state with instructions = None }
                else
                    state))

    member _.ClearContext(id) =
        owner.ReadOrChange(fun () ->
            edit id (fun state ->
                let instructions =
                    state.instructions
                    |> Option.map (function
                        | key, InstructionSnapshot.Rendered rendered ->
                            key, InstructionSnapshot.PreparedLength rendered.Length
                        | other -> other)

                { clearTemporaryInstructions state with
                    instructions = instructions
                    observation = None
                    observationTicket = None
                    context = ContextView.Full None
                }))

    member _.ClearSessionProgress(id) =
        owner.Settle(fun () -> edit id clearProgress)

    member _.ClearClosed(ids) =
        owner.Settle(fun () ->
            for id in ids do
                let state = live id

                let activeTurn =
                    match state.activeTurn with
                    | Some(ActiveTurn.Group _) -> None
                    | other -> other

                replace
                    id
                    { clearProgress state with
                        activeTurn = activeTurn
                        preferOrdinary = false
                        suspension = None
                    }

                state.suspension
                |> Option.iter (fun turn -> turn.settled.TrySetResult() |> ignore))

    member _.Instructions(id, key) =
        owner.ReadOrChange(fun () ->
            let state = live id

            match state.step with
            | Some {
                       mode = TurnMode.NonInteractive instructions
                   } -> instructions
            | Some { mode = TurnMode.Interactive }
            | None -> state.instructions
            |> Option.bind (fun (prior, snapshot) -> if key = prior then Some snapshot else None))

    member _.CacheInstructions(id, key, snapshot) =
        owner.ReadOrChange(fun () ->
            let current = live id

            if current.instructions.IsNone && not (nonInteractive current) then
                let cached =
                    forSessions (fun id state ->
                        if state.instructions.IsSome then
                            Some(id, state.step)
                        else
                            None)

                if cached.Length >= 256 then
                    for id, step in cached do
                        if step.IsNone then
                            edit id (fun state ->
                                { state with
                                    instructions = None
                                    context = withoutAnchor state.context
                                })

            edit id (fun state ->
                let cached = Some(key, snapshot)

                match state.step with
                | Some({ mode = TurnMode.NonInteractive _ } as step) ->
                    { state with
                        step =
                            Some
                                { step with
                                    mode = TurnMode.NonInteractive cached
                                }
                    }
                | Some { mode = TurnMode.Interactive }
                | None -> { state with instructions = cached }))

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

    member _.BeginInlineWait(id) =
        owner.ReadOrChange(fun () ->
            editTask id (fun state ->
                { state with
                    inlineReply = Some InlineReply.Waiting
                }))

    member _.AbandonInlineWait(id) =
        owner.Settle(fun () -> editTask id (fun state -> { state with inlineReply = None }))

    member _.WaitingInline id =
        owner.ReadOrChange(fun () -> (taskLive id).inlineReply.IsSome)

    /// Returns the result if completion needs to notify the Session.
    member _.FinishTask(id, outcome) =
        owner.Settle(fun () ->
            match (taskLive id).inlineReply with
            | Some InlineReply.Waiting ->
                editTask id (fun state ->
                    { state with
                        inlineReply = Some(InlineReply.Finished outcome)
                    })

                None
            | Some(InlineReply.Finished _) -> None
            | None -> Some outcome)

    /// Returns the inline result if completion won the race.
    member _.EndInlineWait(id) =
        run (fun () ->
            owner.Settle(fun () ->
                match (taskLive id).inlineReply with
                | Some reply ->
                    editTask id (fun state -> { state with inlineReply = None })

                    match reply with
                    | InlineReply.Finished outcome -> Some outcome
                    | InlineReply.Waiting -> None
                | None -> None))
