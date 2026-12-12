namespace Galatea.Agent

open Galatea.Core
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
                        TextBoundary.utf8PrefixLength remaining text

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
        worker: TaskCompletionSource
        turnCancellation: CancellationToken
        execute: CancellationToken option -> Task<unit>
    }

[<NoEquality; NoComparison>]
type private ToolExecution =
    | Queued of LinkedListNode<ToolWork>
    | Running of OperationCancellation
    | Settling

type internal HostTaskRunner(store: Store, config: HostConfig, shutdown: CancellationToken, owner: ScheduleOwner) =
    let pending = LinkedList<ToolWork>()
    let tasks = Dictionary<TaskId, ToolExecution>()
    let maxTasks = max 1 config.maxTasks
    let mutable leafRunning = 0
    let mutable leafOutstanding = 0L
    let mutable argumentBytes = 0L
    let outstandingLimit = 4L * int64 maxTasks
    let byteLimit = 64L * 1024L * 1024L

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
    let start work leaf =
        let operation =
            OperationCancellation(CancellationTokenSource.CreateLinkedTokenSource(shutdown, work.turnCancellation))

        if leaf then
            leafRunning <- leafRunning + 1

        tasks[work.id] <- Running operation
        dispatch work (Some operation)

    let settleCancelled work =
        tasks[work.id] <- Settling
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
                    start node.Value true
                | _ -> ())

    let registration = shutdown.Register(fun () -> owner.Settle cancelPending)

    interface IDisposable with
        member _.Dispose() = registration.Dispose()

    member _.MaxTasks = maxTasks

    member _.Counts = owner.ReadOrChange(fun () -> leafRunning, pending.Count)

    member _.IsActive(id) =
        owner.ReadOrChange(fun () -> tasks.ContainsKey id)

    member _.Cancel(id) =
        owner.Settle(fun () ->
            match tasks.TryGetValue id with
            | true, Queued node ->
                cancelQueued node
                None
            | true, Running operation -> Some operation
            | _ -> None)
        |> Option.map _.Cancel()
        |> Option.defaultValue Task.CompletedTask

    member _.PublishTask(id) =
        store.Task id |> Option.iter (Event.TaskChanged >> config.publish)

    member this.Start
        (
            record: TaskRecord,
            turnCancellation: CancellationToken,
            tryStart: CancellationToken -> Result<unit, Outcome>,
            run: (string -> unit) -> CancellationToken -> Task<ToolResult>,
            settle: ToolResult -> Outcome option,
            finished: Outcome option -> (unit -> unit) -> unit
        ) =
        let leaf = HostTools.usesLeafSlot record.name
        let query = record.name = BuiltInTool.SessionQuery
        let bytes = 2L * int64 record.arguments.Length

        let completion = TaskSignal.create<unit>()
        let worker = TaskSignal.createCompletion ()

        let execute (token: CancellationToken option) =
            task {
                let! outcome =
                    match token with
                    | None -> Task.FromResult(ToolResult.ofOutcome Outcome.Cancelled)
                    | Some token ->
                        task {
                            let mutable started = false

                            try
                                match
                                    if token.IsCancellationRequested then
                                        Error Outcome.Cancelled
                                    else
                                        tryStart token
                                with
                                | Error refusal -> return ToolResult.ofOutcome refusal
                                | Ok() ->
                                    started <- true
                                    this.PublishTask record.id
                                    let (FileRef output) = record.output
                                    let directory = store.SessionDirectory record.session

                                    let! result =
                                        task {
                                            use writer = new TaskOutput(Path.Combine(directory, output))
                                            return! run writer.Write token
                                        }

                                    if query then
                                        return result
                                    else
                                        let outcome, files = Loop.saveLarge config.inlineChars record.id result.outcome
                                        HostTools.writeSaved directory files
                                        return { result with outcome = outcome }
                            with
                            | :? OperationCanceledException when not started ->
                                return ToolResult.ofOutcome Outcome.Cancelled
                            | :? OperationCanceledException when shutdown.IsCancellationRequested ->
                                return ToolResult.ofOutcome (Outcome.Unknown Recovery.interrupted)
                            | :? OperationCanceledException ->
                                return ToolResult.ofOutcome (Outcome.Unknown "Stopped before it finished.")
                            // boundary: A fault after an edit grant cannot prove that publication failed.
                            | failure ->
                                let outcome =
                                    if started && record.name = BuiltInTool.ApplyPatch then
                                        Outcome.Unknown failure.Message
                                    else
                                        Outcome.Failed failure.Message

                                return ToolResult.ofOutcome outcome
                        }

                let outcome =
                    if query then
                        { outcome with
                            outcome = SessionQuery.boundOutcome config.inlineChars outcome.outcome
                        }
                    else
                        outcome

                let release () =
                    owner.Settle(fun () ->
                        if tasks.Remove record.id && leaf then
                            leafOutstanding <- leafOutstanding - 1L
                            argumentBytes <- argumentBytes - bytes)

                let failCompletion (failure: exn) =
                    try
                        finished None release
                    finally
                        completion.SetException failure
                        // A background call may have no inline waiter. SessionCoordinator also observes the worker.
                        completion.Task.Exception |> ignore

                // A stop or close may already have settled this call. Its durable result wins.
                let prior =
                    try
                        try
                            settle outcome
                        finally
                            if leaf && token.IsSome then
                                releaseSlot ()
                    // boundary: Release the task's waiters before propagating a settlement failure.
                    with failure ->
                        failCompletion failure
                        reraise ()

                // A subscriber can fail after commit. The model must still receive the durable result.
                try
                    if prior.IsNone then
                        this.PublishTask record.id
                finally
                    try
                        finished (Some(defaultArg prior outcome.outcome)) release
                    // boundary: Release the task's waiters before propagating a delivery failure.
                    with failure ->
                        failCompletion failure
                        reraise ()

                    completion.SetResult()
            }

        let work =
            {
                id = record.id
                worker = worker
                turnCancellation = turnCancellation
                execute = execute
            }

        owner.ReadOrChange(fun () ->
            if
                leaf
                && (leafOutstanding >= outstandingLimit || argumentBytes + bytes > byteLimit)
            then
                Error(Outcome.Denied "Tool queue capacity reached. Wait for outstanding tasks to finish.")
            else
                if leaf then
                    leafOutstanding <- leafOutstanding + 1L
                    argumentBytes <- argumentBytes + bytes

                if shutdown.IsCancellationRequested then
                    settleCancelled work
                elif leaf && leafRunning >= maxTasks then
                    tasks.Add(record.id, Queued(pending.AddLast work))
                else
                    start work leaf

                Ok(completion.Task :> Task, worker.Task))
