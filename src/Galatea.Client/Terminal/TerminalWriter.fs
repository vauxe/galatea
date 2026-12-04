namespace Galatea.Terminal

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

/// One owner for terminal bytes; admission includes both queued and active work.
type internal TerminalWriter(write: TerminalOutput * CancellationToken -> unit) =
    let gate = obj ()
    let mutable busy = false
    let mutable closed = false

    let requests =
        new BlockingCollection<TerminalOutput * CancellationToken * TaskCompletionSource<int64>>(1)

    let thread =
        Thread(
            ThreadStart(fun () ->
                for output, cancellation, completion in requests.GetConsumingEnumerable() do
                    let result =
                        try
                            cancellation.ThrowIfCancellationRequested()

                            if output.Length > 0 then
                                write (output, cancellation)

                            Ok(Stopwatch.GetTimestamp())
                        // boundary: Dedicated terminal writer thread captures device write faults for the caller.
                        with error ->
                            Error error

                    lock gate (fun () ->
                        busy <- false

                        match result with
                        | Ok writtenAt -> completion.SetResult writtenAt
                        | Error error -> completion.SetException error))
        )

    do
        thread.IsBackground <- true
        thread.Name <- "terminal-output"
        thread.Start()

    member _.WriteAsync(output, cancellation) =
        let completion =
            TaskCompletionSource<int64>(TaskCreationOptions.RunContinuationsAsynchronously)

        lock gate (fun () ->
            ObjectDisposedException.ThrowIf(closed, "TerminalWriter")

            if busy then
                invalidOp "Terminal output already has a write in flight."

            busy <- true
            requests.Add((output, cancellation, completion)))

        completion.Task

    member this.WriteTextAsync(text, cancellation) =
        this.WriteAsync(TerminalOutput.Text text, cancellation)

    interface IDisposable with
        member _.Dispose() =
            let close =
                lock gate (fun () ->
                    if closed then
                        false
                    else
                        closed <- true
                        requests.CompleteAdding()
                        true)

            if close then
                thread.Join()
                requests.Dispose()
