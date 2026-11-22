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

module Recovery =
    let interrupted = "The host stopped before this task finished."

    let plan (tasks: TaskRecord list) (path: Message list) =
        let outcome (task: TaskRecord) =
            match task.state with
            | TaskState.Running -> Outcome.Unknown interrupted
            | TaskState.Pending
            | TaskState.WaitingForPermission _
            | TaskState.WaitingForAnswer -> Outcome.Cancelled
            | TaskState.Done result -> result

        let before, latest =
            match
                path
                |> List.tryFindIndexBack (fun message ->
                    match message.body with
                    | MessageBody.Assistant _ -> true
                    | _ -> false)
            with
            | Some index -> List.splitAt index path
            | None -> path, []

        let turnId, latestCalls =
            match latest with
            | { id = id
                body = MessageBody.Assistant turn } :: _ -> Some id, turn.calls
            | _ -> None, []

        let pairedCalls messages =
            messages
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Result(id, _) -> Some id
                | _ -> None)
            |> Set.ofList

        let paired = pairedCalls latest
        let earlierCalls = pairedCalls before

        let outcomes =
            tasks
            |> List.filter (fun task ->
                match task.turn with
                | Some _ -> task.turn = turnId
                | None -> not (earlierCalls.Contains task.callId))
            |> List.map (fun task -> (task.callId, task.name, task.arguments), outcome task)
            |> Map.ofList

        let started =
            path
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Result(_, TaskReply.Started(task, _)) -> Some task
                | _ -> None)
            |> Set.ofList

        let reported =
            path
            |> List.choose (fun message ->
                match message.body with
                | MessageBody.Input(Source.Task task, _) -> Some task
                | _ -> None)
            |> Set.ofList

        { settle =
            tasks
            |> List.choose (fun task ->
                match task.state with
                | TaskState.Done _ -> None
                | _ -> Some(task.id, outcome task))
          results =
            latestCalls
            |> List.filter (fun call -> not (paired.Contains call.id))
            |> List.map (fun call ->
                let result = Map.tryFind (call.id, call.name, call.arguments) outcomes
                call.id, Option.defaultValue Outcome.Cancelled result)
          notices =
            tasks
            |> List.choose (fun task ->
                if started.Contains task.id && not (reported.Contains task.id) then
                    let parts =
                        match task.state with
                        | TaskState.Done result -> Loop.describeOutcome task result
                        | TaskState.Running -> [ Part.Text interrupted ]
                        | TaskState.Pending
                        | TaskState.WaitingForPermission _
                        | TaskState.WaitingForAnswer -> [ Part.Text "The task was cancelled before it started." ]

                    Some(task.id, parts)
                else
                    None) }

    let apply (store: Store) (session: SessionId) (plan: RecoveryPlan) (now: DateTimeOffset) =
        store.ApplyRecovery(session, plan, now)

    let recover (store: Store) (sessions: Session list) (now: DateTimeOffset) =
        for session in sessions do
            store.Recover(session.id, plan, now)
