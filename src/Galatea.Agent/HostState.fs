namespace Galatea.Agent

open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels

/// An admitted operation can be cancelled by the host while its worker is releasing it.
type internal OperationCancellation(source: CancellationTokenSource) =
    let gate = Lock()
    let token = source.Token
    let mutable releasing = false
    let mutable cancelled = Task.CompletedTask

    let release =
        lazy
            (task {
                let pending =
                    Galatea.Sync.withLock gate (fun () ->
                        releasing <- true
                        cancelled)

                try
                    do! pending
                finally
                    source.Dispose()
            })

    member _.Token = token
    member _.IsCancellationRequested = token.IsCancellationRequested

    member _.Cancel() =
        Galatea.Sync.withLock gate (fun () ->
            if not releasing && not token.IsCancellationRequested then
                // CancelAsync marks the token immediately and invokes registered callbacks asynchronously.
                cancelled <- source.CancelAsync()

            cancelled)

    member _.Run(work: unit -> Task<'value>, ?preserveCancelledResult: 'value -> bool) =
        task {
            let! outcome =
                task {
                    try
                        let! result = work ()
                        return Ok result
                    // boundary: The worker owns the source even when its operation fails.
                    with failure ->
                        return Error failure
                }

            match outcome with
            | Error failure ->
                try
                    do! release.Value
                // boundary: Cancellation callback faults are secondary to a failed worker operation.
                with cleanup ->
                    failure.Data["Cancellation cleanup"] <- cleanup

                ExceptionDispatchInfo.Throw failure
                return Unchecked.defaultof<_>
            | Ok result ->
                try
                    do! release.Value
                with cleanup when
                    token.IsCancellationRequested
                    && (preserveCancelledResult |> Option.exists (fun preserve -> preserve result)) ->
                    Diagnostics.Trace.TraceError("Cancellation cleanup failed: {0}", cleanup)

                return result
        }

/// Both lanes have a single reader. Settlement has its own capacity even at peak admission.
type internal ScheduleOwner() =
    let lane size =
        Channel.CreateBounded<unit -> unit>(BoundedChannelOptions(size, SingleReader = true))

    [<ThreadStatic; DefaultValue>]
    static val mutable private SettlementOwners: ScheduleOwner list option

    let requests = lane 128
    let completions = lane 128
    let reader = Lock()

    let drain untilReplied =
        let mutable action = Unchecked.defaultof<unit -> unit>
        let mutable more = true

        while more && not (untilReplied ()) do
            let completed = completions.Reader.TryRead(&action)

            if completed then
                action ()

            let admitted = requests.Reader.TryRead(&action)

            if admitted then
                action ()

            more <- completed || admitted

    let submit (queue: Channel<unit -> unit>) action =
        let mutable reply = ValueNone

        let run () =
            try
                reply <- ValueSome(Ok(action ()))
            // boundary: A failed scheduling command returns its error to the submitting operation.
            with error ->
                reply <- ValueSome(Error error)

        // Register even when full. Reading promotes blocked writers in FIFO order.
        let written = queue.Writer.WriteAsync(run)
        Galatea.Sync.withLock reader (fun () -> drain (fun () -> reply.IsSome))

        // The reader either ran this command or sealed its lane and refused the write.
        if not written.IsCompleted then
            invalidOp "A scheduling write remained pending after draining its lane."

        written.GetAwaiter().GetResult()

        match reply.Value with
        | Ok value -> value
        | Error failure ->
            ExceptionDispatchInfo.Throw failure
            raise failure

    // Settlement callbacks can publish, wake another step and register its worker synchronously.
    // Keep that whole chain on its own lane without passing priority into the next asynchronous turn.
    member internal _.AdmissionWriter = requests.Writer

    member this.DuringSettlement(action) =
        let previous = ScheduleOwner.SettlementOwners
        ScheduleOwner.SettlementOwners <- Some(this :: Option.defaultValue [] previous)

        try
            action ()
        finally
            ScheduleOwner.SettlementOwners <- previous

    member this.ReadOrChange(action) =
        let queue =
            match ScheduleOwner.SettlementOwners with
            | Some owners when List.contains this owners -> completions
            | _ -> requests

        submit queue action

    member _.Settle(action) = submit completions action

    member _.Complete() =
        Galatea.Sync.withLock reader (fun () ->
            requests.Writer.TryComplete() |> ignore
            completions.Writer.TryComplete() |> ignore
            drain (fun () -> false))

[<NoComparison>]
type internal RootCharges =
    {
        active: int
        released: TaskCompletionSource<unit>
    }

/// What happened to a task that a step was waiting for.
type internal TaskSlot =
    | WaitingInline
    | FinishedInline of Outcome
    | Background

/// The host's scheduling facts. Transitions are pure; the host keeps the current value in one cell
/// and applies each transition atomically.
type internal HostState =
    {
        stepping: Set<SessionId>
        rerun: Set<SessionId>
        contextViews: Map<SessionId, ContextView>
        stopBlocks: Map<SessionId, int>
        turnSteps: Map<SessionId, int>
        consecutiveToolFailures: Map<SessionId, int>
        tasks: Map<TaskId, TaskSlot>
    }

/// How a task's result reaches the model. Every task produces exactly one report.
[<RequireQualifiedAccess>]
type internal Report =
    /// The waiting step answers the call with this outcome.
    | Inline of Outcome
    /// The step answers the call with a handle; the outcome follows as a notification.
    | Background
    /// The outcome is delivered as a notification now.
    | Notify of Outcome
    /// Nothing to report: another transition already reported this task.
    | None

module internal HostState =
    let empty =
        {
            stepping = Set.empty
            rerun = Set.empty
            contextViews = Map.empty
            stopBlocks = Map.empty
            turnSteps = Map.empty
            consecutiveToolFailures = Map.empty
            tasks = Map.empty
        }

    let contextView id state =
        state.contextViews.TryFind id |> Option.defaultValue (ContextView.Full None)

    let setMicrocompaction id plan state =
        { state with
            contextViews = state.contextViews.Add(id, ContextView.Microcompacted plan)
        }

    let recordReportedInput id message state =
        match contextView id state with
        | ContextView.Microcompacted _ -> state
        | ContextView.Full _ ->
            { state with
                contextViews = state.contextViews.Add(id, ContextView.Full(Some message))
            }

    let clearContext id state =
        { state with
            contextViews = state.contextViews.Remove id
        }

    let invalidateReportedInput id state =
        match contextView id state with
        | ContextView.Full(Some _) -> clearContext id state
        | _ -> state

    let stopBlockCount id state =
        state.stopBlocks |> Map.tryFind id |> Option.defaultValue 0

    let incrementStopBlocks id state =
        { state with
            stopBlocks = state.stopBlocks.Add(id, stopBlockCount id state + 1)
        }

    let resetStopBlocks id state =
        { state with
            stopBlocks = state.stopBlocks.Remove id
        }

    let resetTurnSteps id state =
        { state with
            turnSteps = state.turnSteps.Remove id
        }

    let modelStepped id state =
        { state with
            turnSteps = state.turnSteps.Change(id, fun count -> Some(defaultArg count 0 + 1))
        }

    let recordToolOutcome id outcome state =
        match outcome with
        | Outcome.Returned _ ->
            { state with
                consecutiveToolFailures = state.consecutiveToolFailures.Remove id
            }
        | Outcome.Failed _
        | Outcome.Unknown _ ->
            { state with
                consecutiveToolFailures =
                    state.consecutiveToolFailures.Change(id, fun count -> Some(defaultArg count 0 + 1))
            }
        | Outcome.Cancelled
        | Outcome.Denied _ -> state

    let resetSessionMetrics id state =
        { state with
            consecutiveToolFailures = state.consecutiveToolFailures.Remove id
        }
        |> resetTurnSteps id

    let clearSession id state =
        clearContext id state |> resetStopBlocks id |> resetSessionMetrics id

    /// Starts a loop unless one runs; a wake during a loop asks it to run once more.
    let wake id state =
        if state.stepping.Contains id then
            { state with
                rerun = state.rerun.Add id
            },
            false
        else
            { state with
                stepping = state.stepping.Add id
            },
            true

    /// Occupies an idle Session for exclusive work such as compaction; a busy Session is refused.
    let tryBegin id state =
        if state.stepping.Contains id then
            state, false
        else
            { state with
                stepping = state.stepping.Add id
            },
            true

    /// Ends a loop and reports whether it must start again.
    let loopEnded id state =
        { state with
            stepping = state.stepping.Remove id
            rerun = state.rerun.Remove id
        },
        state.rerun.Contains id

    let clearRerun id state =
        { state with
            rerun = state.rerun.Remove id
        }

    /// An interrupt discards pending reruns, so the loop stays stopped.
    let interrupt id state =
        clearRerun id state |> resetStopBlocks id

    let taskStarted id background state =
        let slot = if background then Background else WaitingInline

        { state with
            tasks = state.tasks.Add(id, slot)
        }

    let taskFinished id outcome state =
        match state.tasks.TryFind id with
        | Some Background ->
            { state with
                tasks = state.tasks.Remove id
            },
            Report.Notify outcome
        | Some WaitingInline ->
            { state with
                tasks = state.tasks.Add(id, FinishedInline outcome)
            },
            Report.None
        | Some(FinishedInline _) -> state, Report.None
        | None -> state, Report.Notify outcome

    let waitEnded id state =
        match state.tasks.TryFind id with
        | Some(FinishedInline outcome) ->
            { state with
                tasks = state.tasks.Remove id
            },
            Report.Inline outcome
        | Some WaitingInline ->
            { state with
                tasks = state.tasks.Add(id, Background)
            },
            Report.Background
        | Some Background -> state, Report.Background
        | None -> state, Report.None
