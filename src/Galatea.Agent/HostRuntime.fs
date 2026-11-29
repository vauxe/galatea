namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type internal CallReply =
    | Answered of TaskReply
    | Waiting of TaskRecord * reviewedTarget: Target * adapter: ToolAdapter option

type internal SuspendedTurn =
    { replies: (string * CallReply) list
      interrupted: bool
      settled: TaskCompletionSource<unit> }

[<RequireQualifiedAccess>]
type internal InstructionSnapshot =
    | PreparedLength of int
    | Rendered of string

[<RequireQualifiedAccess>]
type DeleteSessionError =
    | NotFound
    | ActiveSubtree
    | Stopping

[<RequireQualifiedAccess>]
type IsolatedSendError =
    | Busy
    | Unavailable of string

/// Lock order is lifecycle, scheduling, task runner, Store. Callbacks publish after scheduling is released.
type internal HostRuntime() =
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
    let instructionSnapshots = Dictionary<SessionId, string * InstructionSnapshot>()

    let stepTokens = Dictionary<SessionId, CancellationTokenSource>()
    let isolatedInputs = Dictionary<SessionId, MessageId>()
    let stepPublications = Dictionary<SessionId, TaskCompletionSource<unit>>()
    let childWaiters = Dictionary<SessionId, TaskCompletionSource<Outcome>>()
    let work = Dictionary<SessionId, HashSet<Task>>()

    member _.Track(id, running: Task) =
        lock gate (fun () ->
            match work.TryGetValue id with
            | true, tasks -> tasks.Add running |> ignore
            | false, _ -> work.Add(id, HashSet([ running ])))

        running.ContinueWith(
            (fun (_: Task) ->
                lock gate (fun () ->
                    let tasks = work[id]
                    tasks.Remove running |> ignore

                    if tasks.Count = 0 then
                        work.Remove id |> ignore)),
            TaskScheduler.Default
        )
        |> ignore

    static member WaitForIdle(timeout: TimeSpan, pending: unit -> Task array) =
        task {
            let mutable active = pending ()

            if active.Length > 0 && timeout > TimeSpan.Zero then
                use deadline = new CancellationTokenSource()
                let expired = Task.Delay(timeout, deadline.Token)
                let mutable waiting = true

                while active.Length > 0 && waiting do
                    let! finished = Task.WhenAny(Task.WhenAll active, expired)
                    waiting <- finished <> expired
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
    member _.InstructionSnapshots = instructionSnapshots
    member _.StepTokens = stepTokens
    member _.IsolatedInputs = isolatedInputs
    member _.StepPublications = stepPublications
    member _.ChildWaiters = childWaiters
    member _.Work = work
