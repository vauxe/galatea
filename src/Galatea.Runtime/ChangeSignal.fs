namespace Galatea.Runtime

open System.Threading
open System.Threading.Tasks

/// Coalesces changes while each waiter samples authoritative state independently.
type internal ChangeSignal() =
    let gate = obj ()
    let changed = Event<unit>()

    let create () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable next = create ()

    member _.Changed = changed.Publish

    member _.Pulse() =
        let previous =
            lock gate (fun () ->
                let previous = next
                next <- create ()
                previous)

        previous.TrySetResult() |> ignore
        changed.Trigger()

    member _.WaitUntil(sample: unit -> 'T option, cancellation: CancellationToken) : Task<'T> =
        task {
            let mutable result = None

            while result.IsNone do
                // Capture before sampling: a change during the sample completes this exact generation.
                let pending = lock gate (fun () -> next.Task)
                cancellation.ThrowIfCancellationRequested()

                match sample () with
                | Some value -> result <- Some value
                | None -> do! pending.WaitAsync cancellation

            return result.Value
        }
