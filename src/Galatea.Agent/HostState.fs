namespace Galatea.Agent

/// What happened to a task that a step was waiting for.
type internal TaskSlot =
    {
        /// The step stopped waiting; completion must arrive as a notification.
        background: bool
        /// Completed, but the waiting step has not yet taken the result.
        outcome: Outcome option
    }

/// The host's scheduling facts. Transitions are pure; the host keeps the current value in one cell
/// and applies each transition atomically.
type internal HostState =
    { stepping: Set<SessionId>
      rerun: Set<SessionId>
      tasks: Map<TaskId, TaskSlot> }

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
        { stepping = Set.empty
          rerun = Set.empty
          tasks = Map.empty }

    /// Starts a loop unless one runs; a wake during a loop asks it to run once more.
    let wake id state =
        if state.stepping.Contains id then
            { state with
                rerun = state.rerun.Add id },
            false
        else
            { state with
                stepping = state.stepping.Add id },
            true

    /// Occupies an idle Session for exclusive work such as compaction; a busy Session is refused.
    let tryBegin id state =
        if state.stepping.Contains id then
            state, false
        else
            { state with
                stepping = state.stepping.Add id },
            true

    /// Ends a loop and reports whether it must start again.
    let loopEnded id state =
        { state with
            stepping = state.stepping.Remove id
            rerun = state.rerun.Remove id },
        state.rerun.Contains id

    /// An interrupt discards pending reruns, so the loop stays stopped.
    let interrupt id state =
        { state with
            rerun = state.rerun.Remove id }

    /// Registers a started task. A task started after the step answered (an approved prompt) is background from the start.
    let taskStarted id background state =
        { state with
            tasks =
                state.tasks.Add(
                    id,
                    { background = background
                      outcome = None }
                ) }

    /// Records a finished task.
    let taskFinished id outcome state =
        match state.tasks.TryFind id with
        | Some slot when slot.background ->
            { state with
                tasks = state.tasks.Remove id },
            Report.Notify outcome
        | Some slot ->
            { state with
                tasks = state.tasks.Add(id, { slot with outcome = Some outcome }) },
            Report.None
        | None -> state, Report.Notify outcome

    /// The waiting step stops waiting: it takes a finished outcome, or leaves the task to notify later.
    let waitEnded id state =
        match state.tasks.TryFind id with
        | Some { outcome = Some outcome } ->
            { state with
                tasks = state.tasks.Remove id },
            Report.Inline outcome
        | Some slot ->
            { state with
                tasks = state.tasks.Add(id, { slot with background = true }) },
            Report.Background
        | None -> state, Report.None
