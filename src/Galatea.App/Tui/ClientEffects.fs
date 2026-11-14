namespace Galatea.Tui

open System
open System.Diagnostics
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

[<RequireQualifiedAccess>]
type SendOutcome =
    | Sent
    | Problem of ProtocolProblem
    | TimedOut
    | Failed of exn

/// Sends one connection's requests in admission order without blocking the UI dispatcher.
/// Completion carries the connection that accepted the request so a replaced connection can
/// ignore a late result. The host must reject callbacks after shutdown or connection replacement.
/// Capacity counts waiting requests in addition to the current write.
type OrderedConnectionSender<'connection>
    (
        connection: 'connection,
        send: 'connection -> Request -> CancellationToken -> Task<Result<unit, ProtocolProblem>>,
        completed: 'connection -> Request -> SendOutcome -> Task<unit>,
        capacity: int,
        timeout: TimeSpan,
        lifetime: CancellationToken
    ) =
    do
        if capacity < 1 then
            invalidArg (nameof capacity) "Send capacity must be positive."

        if timeout <= TimeSpan.Zero then
            invalidArg (nameof timeout) "Send timeout must be positive."

    let lifetimeSource = CancellationTokenSource.CreateLinkedTokenSource lifetime
    let cancellation = lifetimeSource.Token
    let options = BoundedChannelOptions capacity

    do
        options.SingleReader <- true
        options.SingleWriter <- false
        options.FullMode <- BoundedChannelFullMode.Wait

    let queue = Channel.CreateBounded<Request> options
    let mutable aborted = 0

    let report request outcome =
        if Volatile.Read(&aborted) = 0 then
            completed connection request outcome
        else
            Task.FromResult()

    let sendOne request =
        task {
            use observation = CancellationTokenSource.CreateLinkedTokenSource cancellation

            observation.CancelAfter timeout

            let! outcome =
                task {
                    try
                        let! result = send connection request observation.Token

                        return
                            match result with
                            | Ok() -> SendOutcome.Sent
                            | Error problem -> SendOutcome.Problem problem
                    with
                    | :? OperationCanceledException when observation.IsCancellationRequested ->
                        return
                            if cancellation.IsCancellationRequested then
                                SendOutcome.Failed(OperationCanceledException())
                            else
                                SendOutcome.TimedOut
                    // boundary: Ordered connection sender captures physical send failures as SendOutcome.Failed.
                    | error -> return SendOutcome.Failed error
                }

            if not cancellation.IsCancellationRequested then
                do! report request outcome
        }

    let run () =
        task {
            try
                let mutable reading = true

                while reading do
                    let! available = queue.Reader.WaitToReadAsync(cancellation).AsTask()

                    if available then
                        let mutable request = Unchecked.defaultof<Request>

                        while queue.Reader.TryRead(&request) && not cancellation.IsCancellationRequested do
                            do! sendOne request
                    else
                        reading <- false
            with :? OperationCanceledException ->
                ()
        }

    // The worker starts off the dispatcher even if an injected sender does synchronous work
    // before returning its Task.
    let worker = Task.Run(Func<Task>(fun () -> run () :> Task))

    do
        worker.ContinueWith(fun (_: Task) ->
            queue.Writer.TryComplete() |> ignore
            lifetimeSource.Dispose())
        |> ignore

    member _.TrySend(request: Request) =
        Volatile.Read(&aborted) = 0
        && not cancellation.IsCancellationRequested
        && queue.Writer.TryWrite request

    member _.Completion = worker

    /// Stop admitting requests and complete after every accepted send observation finishes.
    /// Close can still abort a blocked or queued write while Finish is pending.
    member _.Finish() : Task =
        queue.Writer.TryComplete() |> ignore
        worker

    member _.Close() =
        if Interlocked.Exchange(&aborted, 1) = 0 then
            queue.Writer.TryComplete() |> ignore

            try
                lifetimeSource.Cancel()
            with :? ObjectDisposedException ->
                ()

    interface IDisposable with
        member this.Dispose() = this.Close()
