namespace Galatea

open System.Threading
open System.Threading.Tasks

module internal Sync =
    let inline withLock (gate: Lock) ([<InlineIfLambda>] action: unit -> 'T) =
        gate.Enter()

        try
            action ()
        finally
            gate.Exit()

    let onDisposeAsync (action: unit -> Task) =
        { new System.IAsyncDisposable with
            member _.DisposeAsync() = ValueTask(action ())
        }

    let observeFault (work: Task) =
        work.ContinueWith(
            (fun (failed: Task) -> failed.Exception |> ignore),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted
            ||| TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore
