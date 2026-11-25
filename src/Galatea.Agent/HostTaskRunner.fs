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

type private TaskOutput(path: string) =
    let gate = obj ()
    let mutable disposed = false

    let writer =
        lazy
            (Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore

             let file =
                 new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)

             new StreamWriter(file, UTF8Encoding(false), AutoFlush = true))

    member _.Write(text: string) =
        lock gate (fun () ->
            ObjectDisposedException.ThrowIf(disposed, "TaskOutput")
            writer.Value.Write text)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                disposed <- true

                if writer.IsValueCreated then
                    writer.Value.Dispose())

type internal HostTaskRunner(store: Store, config: HostConfig, gate, shutdown: CancellationToken) =
    let slots = new SemaphoreSlim(config.maxTasks)
    let tokens = Dictionary<TaskId, CancellationTokenSource * Task>()
    let mutable leafRunning = 0
    let mutable leafPending = 0

    let publishTask id =
        store.Task id |> Option.iter (Event.TaskChanged >> config.publish)

    member _.Counts = Volatile.Read(&leafRunning), Volatile.Read(&leafPending)

    member _.TryGet(id) =
        lock gate (fun () -> tokens.TryGetValue id)

    member _.IsActive(id) =
        lock gate (fun () -> tokens.ContainsKey id)

    member _.Start
        (record: TaskRecord, canRun, run: (string -> unit) -> CancellationToken -> Task<Outcome>, finished, report)
        =
        let cancellation = CancellationTokenSource.CreateLinkedTokenSource shutdown

        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        lock gate (fun () -> tokens.Add(record.id, (cancellation, completion.Task)))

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
                                lock gate (fun () ->
                                    if not cancellation.IsCancellationRequested && canRun () then
                                        store.SetTaskState(record.id, TaskState.Running, config.clock ()) |> ignore
                                        started <- true)

                                if started then
                                    publishTask record.id
                                    let (FileRef output) = record.output
                                    let directory = store.SessionDirectory record.session

                                    let! result =
                                        task {
                                            use writer = new TaskOutput(Path.Combine(directory, output))
                                            return! run writer.Write cancellation.Token
                                        }

                                    if record.name = SessionHistory.spec.name then
                                        return result
                                    else
                                        let outcome, files = Loop.saveLarge config.inlineChars record.id result
                                        HostTools.writeSaved directory files
                                        return outcome
                                else
                                    return Outcome.Cancelled
                            finally
                                if leaf then
                                    Interlocked.Decrement(&leafRunning) |> ignore
                                    slots.Release() |> ignore
                        with
                        | :? OperationCanceledException when not started -> return Outcome.Cancelled
                        | :? OperationCanceledException when shutdown.IsCancellationRequested ->
                            return Outcome.Unknown(Recovery.interruptionFor record)
                        | :? OperationCanceledException -> return Outcome.Unknown "Stopped before it finished."
                        // boundary: A tool fault becomes that task's failure; the host keeps serving other work.
                        | failure -> return Outcome.Failed failure.Message
                    }

                let outcome =
                    if record.name = SessionHistory.spec.name then
                        SessionHistory.boundOutcome config.inlineChars outcome
                    else
                        outcome

                let mutable decision = Report.None

                try
                    let changed =
                        lock gate (fun () ->
                            match store.SetTaskState(record.id, TaskState.Done outcome, config.clock ()) with
                            | Some(TaskState.Done _)
                            | None -> false
                            | Some _ -> true)

                    if changed then
                        publishTask record.id
                finally
                    try
                        lock gate (fun () ->
                            tokens.Remove record.id |> ignore
                            decision <- finished outcome)
                    finally
                        cancellation.Dispose()
                        completion.TrySetResult() |> ignore

                    match decision with
                    | Report.Notify outcome -> report outcome
                    | _ -> ()
            }

        completion.Task :> Task, Task.Run(fun () -> execute () :> Task)

    interface IDisposable with
        member _.Dispose() = slots.Dispose()
