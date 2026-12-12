namespace Galatea.App.Common

open System
open System.Threading.Tasks
open Galatea

/// One wait budget for independent host resources. A timeout does not prove termination.
module internal ResourceCleanup =
    let timeout = TimeSpan.FromSeconds 5.

    let close (timeout: TimeSpan) (resources: (string * (unit -> Task)) list) =
        task {
            if timeout <= TimeSpan.Zero then
                invalidArg "timeout" "Cleanup timeout must be positive."

            let pending =
                resources
                |> List.map (fun (name, release) ->
                    name,
                    Task.Run<string option>(fun () ->
                        task {
                            try
                                do! release ()
                                return None
                            // boundary: Ordered cleanup isolates per-resource failure so remaining resources still close.
                            with failure ->
                                return Some(name + ": " + failure.Message)
                        }))

            let joined = pending |> List.map snd |> Task.WhenAll

            try
                let! _ = joined.WaitAsync timeout
                ()
            with :? TimeoutException ->
                ()

            return
                pending
                |> List.choose (fun (name, work) ->
                    if work.IsCompletedSuccessfully then
                        work.Result
                    else
                        Some(
                            name
                            + ": cleanup did not finish within the wait limit; resource state is unknown."
                        ))
        }

/// Serializes operations and drains admitted waiters before disposing the semaphore.
type internal AsyncResourceGate(stopped: System.Threading.CancellationToken) =
    let gate = new System.Threading.SemaphoreSlim(1, 1)
    let sync = System.Threading.Lock()

    let drained =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable active = 0
    let mutable closing = false

    let close =
        lazy
            (task {
                Sync.withLock sync (fun () ->
                    closing <- true

                    if active = 0 then
                        drained.SetResult())

                do! drained.Task
                gate.Dispose()
            }
            :> Task)

    member _.Use(cancellation, action: System.Threading.CancellationToken -> Task<'T>) =
        task {
            Sync.withLock sync (fun () ->
                if closing then
                    raise (OperationCanceledException stopped)

                active <- active + 1)

            try
                use linked =
                    System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopped)

                linked.Token.ThrowIfCancellationRequested()
                return! action linked.Token
            finally
                Sync.withLock sync (fun () ->
                    active <- active - 1

                    if closing && active = 0 then
                        drained.SetResult())
        }

    member this.Run(cancellation, action: System.Threading.CancellationToken -> Task<'T>) =
        this.Use(
            cancellation,
            fun linked ->
                task {
                    do! gate.WaitAsync linked

                    try
                        linked.ThrowIfCancellationRequested()
                        return! action linked
                    finally
                        gate.Release() |> ignore
                }
        )

    member _.Close() = close.Value
