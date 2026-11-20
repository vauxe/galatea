namespace Galatea.Agent

open System
open System.IO

/// Execution ownership of one root Session and its descendants. The operating system releases
/// the lock when the owning process exits or crashes, so ownership needs no lease renewal.
type Ownership private (root: SessionId, lock: FileStream) =
    member _.Root = root

    static member private Paths(store: Store, SessionId id) =
        let folder = Path.Combine(store.Directory, "owners")
        Path.Combine(folder, id + ".lock"), Path.Combine(folder, id + ".holder")

    /// Claims a root Session for this host, or returns None while another host owns it. A holder name is
    /// recorded beside the lock so other hosts can say who runs the Session; it is a hint, not the lock.
    static member TryClaim(store: Store, root: SessionId, ?holder: string) =
        let lockPath, holderPath = Ownership.Paths(store, root)

        let held =
            try
                Some(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            with :? IOException ->
                None

        held
        |> Option.map (fun held ->
            try
                holder
                |> Option.iter (fun name ->
                    let temporary = holderPath + "." + Guid.NewGuid().ToString("N")
                    File.WriteAllText(temporary, name)
                    File.Move(temporary, holderPath, true))

                new Ownership(root, held)
            with _ ->
                held.Dispose()
                reraise ())

    /// The holder name last recorded for a root, whether or not that holder still runs.
    static member Holder(store: Store, root: SessionId) =
        let _, holderPath = Ownership.Paths(store, root)

        try
            Some(File.ReadAllText holderPath)
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> None

    interface IDisposable with
        member _.Dispose() = lock.Dispose()

/// What recovery does for one Session: settle tasks, answer unpaired calls, and notify started tasks.
type RecoveryPlan =
    { settle: (TaskId * Outcome) list
      results: (string * Outcome) list
      notices: (TaskId * string) list }

module Recovery =
    let interrupted = "The host stopped before this task finished."

    /// Pure: settles a claimed Session's interrupted work without replaying it.
    /// Running tasks become Unknown; pending and waiting tasks become Cancelled; unpaired calls of the latest
    /// assistant turn receive their results; tasks whose call was already answered with a handle are notified.
    let plan (tasks: TaskRecord list) (path: Message list) =
        let settle =
            tasks
            |> List.choose (fun task ->
                match task.state with
                | TaskState.Running -> Some(task, Outcome.Unknown interrupted)
                | TaskState.Pending
                | TaskState.Waiting -> Some(task, Outcome.Cancelled)
                | TaskState.Done _ -> None)

        let paired =
            path
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Result(callId, _) -> Some callId
                | _ -> None)
            |> Set.ofList

        let latestCalls =
            path
            |> List.rev
            |> List.tryPick (fun message ->
                match message.body with
                | MessageBody.Assistant turn -> Some turn.calls
                | _ -> None)
            |> Option.defaultValue []

        let outcomes =
            settle |> List.map (fun (task, outcome) -> task.callId, outcome) |> Map.ofList

        { settle = settle |> List.map (fun (task, outcome) -> task.id, outcome)
          results =
            latestCalls
            |> List.filter (fun call -> not (paired.Contains call.id))
            |> List.map (fun call -> call.id, outcomes |> Map.tryFind call.id |> Option.defaultValue Outcome.Cancelled)
          notices =
            settle
            |> List.filter (fun (task, _) -> paired.Contains task.callId)
            |> List.map (fun (task, outcome) ->
                task.id,
                match outcome with
                | Outcome.Unknown reason -> reason
                | _ -> "The task was cancelled before it started.") }

    let apply (store: Store) (session: SessionId) (plan: RecoveryPlan) (now: DateTimeOffset) =
        for task, outcome in plan.settle do
            store.SetTaskState(task, TaskState.Done outcome, now) |> ignore

        for callId, outcome in plan.results do
            store.Append(session, MessageBody.Result(callId, TaskReply.Finished outcome), now)
            |> ignore

        for task, text in plan.notices do
            store.Append(session, MessageBody.Input(Source.Task task, [ Part.Text text ]), now)
            |> ignore

    let recover (store: Store) (sessions: Session list) (now: DateTimeOffset) =
        for session in sessions do
            apply store session.id (plan (store.Tasks session.id) (store.Path session.id)) now
