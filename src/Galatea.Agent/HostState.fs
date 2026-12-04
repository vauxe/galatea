namespace Galatea.Agent

open System.Threading.Tasks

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
