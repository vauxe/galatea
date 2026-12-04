namespace Galatea.Agent

open System.Threading
open System.Threading.Tasks
open System.Threading.Channels

/// Both lanes have a single reader. Settlement has its own capacity even at peak admission.
type internal ScheduleOwner() =
    let lane size =
        Channel.CreateBounded<unit -> unit>(BoundedChannelOptions(size, SingleReader = true))

    let settling = new ThreadLocal<bool>()
    let requests = lane 128
    let completions = lane 128

    let signal =
        Channel.CreateBounded<unit>(BoundedChannelOptions(1, SingleReader = true, AllowSynchronousContinuations = true))

    let drain =
        task {
            let mutable open_ = true

            while open_ do
                let! ready = signal.Reader.WaitToReadAsync()
                open_ <- ready
                let mutable wake = ()

                while signal.Reader.TryRead(&wake) do
                    let mutable action = Unchecked.defaultof<unit -> unit>
                    let mutable more = true

                    while more do
                        let settling = completions.Reader.TryRead(&action)

                        if settling then
                            action ()

                        let admitted = requests.Reader.TryRead(&action)

                        if admitted then
                            action ()

                        more <- settling || admitted
        }

    let submit (queue: Channel<unit -> unit>) action =
        let reply =
            TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

        let run () =
            try
                reply.SetResult(action ())
            // boundary: A failed scheduling command returns its error to the submitting operation.
            with error ->
                reply.SetException error

        queue.Writer.WriteAsync(run).AsTask().GetAwaiter().GetResult()
        signal.Writer.TryWrite() |> ignore
        reply.Task.GetAwaiter().GetResult()

    // Settlement callbacks can publish, wake another step and register its worker synchronously.
    // Keep that whole chain on its own lane without passing priority into the next asynchronous turn.
    member internal _.AdmissionWriter = requests.Writer

    member _.DuringSettlement(action) =
        let previous = settling.Value
        settling.Value <- true

        try
            action ()
        finally
            settling.Value <- previous

    member _.ReadOrChange(action) =
        submit (if settling.Value then completions else requests) action

    member _.Settle(action) = submit completions action

    member _.Complete() =
        requests.Writer.TryComplete() |> ignore
        completions.Writer.TryComplete() |> ignore
        signal.Writer.TryWrite() |> ignore
        signal.Writer.TryComplete() |> ignore
        drain.GetAwaiter().GetResult()
        settling.Dispose()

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
