namespace Galatea.Agent

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type internal TaskDelivery =
    | Inline
    | Background
    | Suspended

/// A task keeps the first 16 MiB of UTF-8 output. Writers continue draining after the budget is spent.
type internal TaskOutput(path: string) =
    let gate = Lock()
    let mutable disposed = false
    let mutable full = false
    let maximum = 16L * 1024L * 1024L

    let file =
        lazy
            (Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
             new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1))

    member _.Write(text: string) =
        Galatea.Sync.withLock gate (fun () ->
            ObjectDisposedException.ThrowIf(disposed, "TaskOutput")

            if not full then
                let stream = file.Value
                let remaining = max 0L (maximum - stream.Position)
                let length = Encoding.UTF8.GetByteCount text

                let chars =
                    if int64 length <= remaining then
                        text.Length
                    else
                        let mutable count = 0
                        let mutable used = 0L
                        let mutable runes = text.EnumerateRunes()

                        while used <= remaining && runes.MoveNext() do
                            let rune = runes.Current
                            used <- used + int64 rune.Utf8SequenceLength

                            if used <= remaining then
                                count <- count + rune.Utf16SequenceLength

                        count

                if chars > 0 then
                    let pool = ArrayPool<byte>.Shared
                    let buffer = pool.Rent(int (min (int64 length) remaining))

                    try
                        let count = Encoding.UTF8.GetBytes(text.AsSpan(0, chars), buffer.AsSpan())
                        stream.Write(buffer.AsSpan(0, count))
                    finally
                        pool.Return(buffer, clearArray = true)

                full <- int64 length >= remaining)

    interface IDisposable with
        member _.Dispose() =
            Galatea.Sync.withLock gate (fun () ->
                disposed <- true

                if file.IsValueCreated then
                    file.Value.Dispose())

[<NoEquality; NoComparison>]
type private ToolWork =
    {
        id: TaskId
        completion: TaskCompletionSource<unit>
        worker: TaskCompletionSource
        execute: CancellationToken option -> Task<unit>
    }

[<NoEquality; NoComparison>]
type private ToolExecution =
    | Queued of LinkedListNode<ToolWork>
    | Running of OperationCancellation
    | Settling

type internal HostTaskRunner(store: Store, config: HostConfig, shutdown: CancellationToken, owner: ScheduleOwner) =
    let pending = LinkedList<ToolWork>()
    let tasks = Dictionary<TaskId, ToolExecution * Task>()
    let maxTasks = max 1 config.maxTasks
    let mutable leafRunning = 0

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> config.publish)

    let dispatch work operation =
        let execute () =
            match operation with
            | Some(cancellation: OperationCancellation) ->
                cancellation.Run(fun () -> work.execute (Some cancellation.Token))
            | None -> work.execute None

        Task
            .Run(Func<Task>(fun () -> execute ()))
            .ContinueWith(
                (fun (finished: Task) -> work.worker.SetFromTask finished),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            )
        |> ignore

    // Called only by the scheduling owner. The worker enters the host outside the owner.
    let start work leaf turnCancellation =
        let operation =
            OperationCancellation(CancellationTokenSource.CreateLinkedTokenSource(shutdown, turnCancellation))

        if leaf then
            leafRunning <- leafRunning + 1

        tasks[work.id] <- Running operation, work.completion.Task
        dispatch work (Some operation)

    let settleCancelled work =
        tasks[work.id] <- Settling, work.completion.Task
        dispatch work None

    let cancelQueued (node: LinkedListNode<ToolWork>) =
        pending.Remove node
        settleCancelled node.Value

    let rec cancelPending () =
        match pending.First with
        | NonNull node ->
            cancelQueued node
            cancelPending ()
        | _ -> ()

    let releaseSlot () =
        owner.Settle(fun () ->
            leafRunning <- leafRunning - 1

            if shutdown.IsCancellationRequested then
                cancelPending ()
            else
                match pending.First with
                | NonNull node ->
                    pending.Remove node
                    start node.Value true CancellationToken.None
                | _ -> ())

    let registration = shutdown.Register(fun () -> owner.Settle cancelPending)

    interface IDisposable with
        member _.Dispose() = registration.Dispose()

    member _.MaxTasks = maxTasks

    member _.Counts = owner.ReadOrChange(fun () -> leafRunning, pending.Count)

    member _.Completion(id) =
        owner.ReadOrChange(fun () ->
            match tasks.TryGetValue id with
            | true, (_, completion) -> Some completion
            | _ -> None)

    member _.IsActive(id) =
        owner.ReadOrChange(fun () -> tasks.ContainsKey id)

    member _.Cancel(id) =
        owner.Settle(fun () ->
            match tasks.TryGetValue id with
            | true, (Queued node, _) ->
                cancelQueued node
                None
            | true, (Running operation, _) -> Some operation
            | _ -> None)
        |> Option.map _.Cancel()
        |> Option.defaultValue Task.CompletedTask

    member _.Start
        (
            record: TaskRecord,
            turnCancellation: CancellationToken,
            tryStart: CancellationToken -> bool,
            run: (string -> unit) -> CancellationToken -> Task<ToolResult>,
            settle: ToolResult -> bool,
            finished: Outcome option -> (unit -> unit) -> Outcome option,
            report: Outcome -> unit
        ) =
        let leaf = HostTools.usesLeafSlot record.name

        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let worker =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let execute (token: CancellationToken option) =
            task {
                let! outcome =
                    match token with
                    | None -> Task.FromResult(ToolResult.ofOutcome Outcome.Cancelled)
                    | Some token ->
                        task {
                            let mutable started = false

                            try
                                try
                                    if not token.IsCancellationRequested then
                                        started <- tryStart token

                                    if started then
                                        publishTask record.id
                                        let (FileRef output) = record.output
                                        let directory = store.SessionDirectory record.session

                                        let! result =
                                            task {
                                                use writer = new TaskOutput(Path.Combine(directory, output))
                                                return! run writer.Write token
                                            }

                                        if record.name = SessionQuery.spec.name then
                                            return result
                                        else
                                            let outcome, files =
                                                Loop.saveLarge config.inlineChars record.id result.outcome

                                            HostTools.writeSaved directory files
                                            return { result with outcome = outcome }
                                    else
                                        return ToolResult.ofOutcome Outcome.Cancelled
                                with
                                | :? OperationCanceledException when not started ->
                                    return ToolResult.ofOutcome Outcome.Cancelled
                                | :? OperationCanceledException when shutdown.IsCancellationRequested ->
                                    return ToolResult.ofOutcome (Outcome.Unknown Recovery.interrupted)
                                | :? OperationCanceledException ->
                                    return ToolResult.ofOutcome (Outcome.Unknown "Stopped before it finished.")
                                // boundary: A tool fault becomes that task's failure; the host keeps serving other work.
                                | failure -> return ToolResult.ofOutcome (Outcome.Failed failure.Message)
                            finally
                                if leaf then
                                    releaseSlot ()
                        }

                let outcome =
                    if record.name = SessionQuery.spec.name then
                        { outcome with
                            outcome = SessionQuery.boundOutcome config.inlineChars outcome.outcome
                        }
                    else
                        outcome

                let release () =
                    owner.Settle(fun () -> tasks.Remove record.id |> ignore)

                let failCompletion (failure: exn) =
                    try
                        finished None release |> ignore
                    finally
                        completion.SetException failure
                        // A background call may have no inline waiter. SessionCoordinator also observes the worker.
                        completion.Task.Exception |> ignore

                let changed =
                    try
                        settle outcome
                    // boundary: Release the task's waiters before propagating a settlement failure.
                    with failure ->
                        failCompletion failure
                        reraise ()

                // A subscriber can fail after commit. The model must still receive the durable result.
                try
                    if changed then
                        publishTask record.id
                finally
                    let notification =
                        try
                            finished (Some outcome.outcome) release
                        // boundary: Release the task's waiters before propagating a delivery failure.
                        with failure ->
                            failCompletion failure
                            reraise ()

                    completion.SetResult()

                    notification |> Option.iter report
            }

        let work =
            {
                id = record.id
                completion = completion
                worker = worker
                execute = execute
            }

        owner.ReadOrChange(fun () ->
            if shutdown.IsCancellationRequested then
                settleCancelled work
            elif leaf && leafRunning >= maxTasks then
                tasks.Add(record.id, (Queued(pending.AddLast work), completion.Task))
            else
                start work leaf turnCancellation)

        completion.Task :> Task, worker.Task
