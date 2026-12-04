namespace Galatea.Agent

open System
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
    let gate = obj ()
    let mutable disposed = false
    let mutable full = false
    let maximum = 16L * 1024L * 1024L

    let file =
        lazy
            (Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
             new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1))

    member _.Write(text: string) =
        lock gate (fun () ->
            ObjectDisposedException.ThrowIf(disposed, "TaskOutput")

            if not full then
                let stream = file.Value
                let remaining = max 0L (maximum - stream.Position)
                let length = Encoding.UTF8.GetByteCount text

                if int64 length <= remaining then
                    stream.Write(Encoding.UTF8.GetBytes text)
                    full <- int64 length = remaining
                else
                    let mutable count = 0
                    let mutable used = 0L
                    let mutable runes = text.EnumerateRunes()

                    while used <= remaining && runes.MoveNext() do
                        let rune = runes.Current
                        used <- used + int64 rune.Utf8SequenceLength

                        if used <= remaining then
                            count <- count + rune.Utf16SequenceLength

                    stream.Write(Encoding.UTF8.GetBytes(text.Substring(0, count)))
                    full <- true)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                disposed <- true

                if file.IsValueCreated then
                    file.Value.Dispose())

type internal HostTaskRunner(store: Store, config: HostConfig, shutdown: CancellationToken, ?owner: ScheduleOwner) =
    // Host callbacks run outside this gate; token removal and scheduling settlement are atomic in HostRuntime.
    let owner = owner |> Option.defaultWith ScheduleOwner
    let slots = new SemaphoreSlim(config.maxTasks)
    let tokens = Dictionary<TaskId, CancellationTokenSource * Task>()
    let mutable leafRunning = 0
    let mutable leafPending = 0

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> config.publish)

    member _.Counts = Volatile.Read(&leafRunning), Volatile.Read(&leafPending)

    member _.TryGet(id) =
        owner.ReadOrChange(fun () -> tokens.TryGetValue id)

    member _.IsActive(id) =
        owner.ReadOrChange(fun () -> tokens.ContainsKey id)

    member _.Start
        (
            record: TaskRecord,
            turnCancellation: CancellationToken,
            tryStart: CancellationToken -> bool,
            run: (string -> unit) -> CancellationToken -> Task<ToolResult>,
            settle: ToolResult -> bool,
            finished,
            report
        ) =
        let cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(shutdown, turnCancellation)

        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        owner.ReadOrChange(fun () -> tokens.Add(record.id, (cancellation, completion.Task)))

        let execute () =
            task {
                let mutable started = false
                let leaf = HostTools.usesLeafSlot record.name

                let! outcome =
                    task {
                        try
                            if leaf then
                                Interlocked.Increment(&leafPending) |> ignore

                                try
                                    do! slots.WaitAsync cancellation.Token
                                finally
                                    Interlocked.Decrement(&leafPending) |> ignore

                                Interlocked.Increment(&leafRunning) |> ignore

                            try
                                if not cancellation.IsCancellationRequested then
                                    started <- tryStart cancellation.Token

                                if started then
                                    publishTask record.id
                                    let (FileRef output) = record.output
                                    let directory = store.SessionDirectory record.session

                                    let! result =
                                        task {
                                            use writer = new TaskOutput(Path.Combine(directory, output))
                                            return! run writer.Write cancellation.Token
                                        }

                                    if record.name = SessionQuery.spec.name then
                                        return result
                                    else
                                        let outcome, files = Loop.saveLarge config.inlineChars record.id result.outcome
                                        HostTools.writeSaved directory files
                                        return { result with outcome = outcome }
                                else
                                    return ToolResult.ofOutcome Outcome.Cancelled
                            finally
                                if leaf then
                                    Interlocked.Decrement(&leafRunning) |> ignore
                                    slots.Release() |> ignore
                        with
                        | :? OperationCanceledException when not started ->
                            return ToolResult.ofOutcome Outcome.Cancelled
                        | :? OperationCanceledException when shutdown.IsCancellationRequested ->
                            return ToolResult.ofOutcome (Outcome.Unknown Recovery.interrupted)
                        | :? OperationCanceledException ->
                            return ToolResult.ofOutcome (Outcome.Unknown "Stopped before it finished.")
                        // boundary: A tool fault becomes that task's failure; the host keeps serving other work.
                        | failure -> return ToolResult.ofOutcome (Outcome.Failed failure.Message)
                    }

                let outcome =
                    if record.name = SessionQuery.spec.name then
                        { outcome with
                            outcome = SessionQuery.boundOutcome config.inlineChars outcome.outcome
                        }
                    else
                        outcome

                let release () =
                    owner.Settle(fun () -> tokens.Remove record.id |> ignore)

                let settleAndPublish () =
                    let failCompletion (failure: exn) =
                        try
                            finished None release |> ignore
                        finally
                            cancellation.Dispose()
                            completion.SetException failure
                            // A background call may have no inline waiter. HostRuntime also observes the worker.
                            completion.Task.Exception |> ignore

                    let changed =
                        try
                            settle outcome
                        with failure ->
                            failCompletion failure
                            reraise ()

                    // A subscriber can fail after commit. The model must still receive the durable result.
                    try
                        if changed then
                            publishTask record.id
                    finally
                        let decision =
                            try
                                finished (Some outcome.outcome) release
                            with failure ->
                                failCompletion failure
                                reraise ()

                        cancellation.Dispose()
                        completion.SetResult()

                        match decision with
                        | Report.Notify outcome -> report outcome
                        | _ -> ()

                owner.DuringSettlement settleAndPublish
            }

        completion.Task :> Task, Task.Run(fun () -> execute () :> Task)

    interface IDisposable with
        member _.Dispose() = slots.Dispose()
