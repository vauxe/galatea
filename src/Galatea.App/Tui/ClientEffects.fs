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
        completed: 'connection -> Request -> SendOutcome -> unit,
        capacity: int,
        timeout: TimeSpan,
        lifetime: CancellationToken
    ) =
    do
        if capacity < 1 then
            invalidArg (nameof capacity) "Send capacity must be positive."

        if timeout <= TimeSpan.Zero then
            invalidArg (nameof timeout) "Send timeout must be positive."

    let gate = obj ()
    let lifetimeSource = CancellationTokenSource.CreateLinkedTokenSource lifetime
    let options = BoundedChannelOptions capacity

    do
        options.SingleReader <- true
        options.SingleWriter <- false
        options.FullMode <- BoundedChannelFullMode.Wait

    let queue = Channel.CreateBounded<Request> options
    let mutable accepting = true
    let mutable aborted = false

    let report request outcome =
        let active = lock gate (fun () -> not aborted)

        if active then
            completed connection request outcome

    let sendOne request =
        task {
            use observation =
                CancellationTokenSource.CreateLinkedTokenSource lifetimeSource.Token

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
                            if lifetimeSource.IsCancellationRequested then
                                SendOutcome.Failed(OperationCanceledException())
                            else
                                SendOutcome.TimedOut
                    | error -> return SendOutcome.Failed error
                }

            if not lifetimeSource.IsCancellationRequested then
                report request outcome
        }

    let run () =
        task {
            try
                let mutable reading = true

                while reading do
                    let! available = queue.Reader.WaitToReadAsync(lifetimeSource.Token).AsTask()

                    if available then
                        let mutable request = Unchecked.defaultof<Request>

                        while queue.Reader.TryRead(&request) && not lifetimeSource.IsCancellationRequested do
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
            lock gate (fun () ->
                accepting <- false
                queue.Writer.TryComplete() |> ignore)

            lifetimeSource.Dispose())
        |> ignore

    member _.TrySend(request: Request) =
        lock gate (fun () ->
            accepting
            && not aborted
            && not lifetimeSource.IsCancellationRequested
            && queue.Writer.TryWrite request)

    member _.Completion = worker

    /// Stop admitting requests and complete after every accepted send observation finishes.
    /// Close can still abort a blocked or queued write while Finish is pending.
    member _.Finish() : Task =
        lock gate (fun () ->
            if accepting then
                accepting <- false
                queue.Writer.TryComplete() |> ignore)

        worker

    member _.Close() =
        let cancel =
            lock gate (fun () ->
                if aborted then
                    false
                else
                    aborted <- true
                    accepting <- false
                    queue.Writer.TryComplete() |> ignore
                    true)

        if cancel then
            try
                lifetimeSource.Cancel()
            with :? ObjectDisposedException ->
                ()

    interface IDisposable with
        member this.Dispose() = this.Close()

/// Saves preference snapshots off the input dispatcher, in write order. At most one
/// save runs and one newer snapshot waits. Replacing a waiting snapshot silently
/// retires its operation: only snapshots passed to save receive completion callbacks.
/// The host must reject callbacks after shutdown and compare operation IDs before
/// applying results. Close returns immediately even when a disk write cannot stop.
type SingleFlightPreferenceSaver<'preferences>
    (save: 'preferences -> Result<unit, string>, completed: string -> Result<unit, string> -> unit) =
    let gate = obj ()
    let mutable pending: (string * 'preferences) option = None
    let mutable running = false
    let mutable closed = false

    let mutable completion =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    do completion.TrySetResult() |> ignore

    let drain () =
        try
            let mutable continueSaving = true

            while continueSaving do
                let next =
                    lock gate (fun () ->
                        if closed then
                            pending <- None

                        match pending with
                        | Some snapshot ->
                            pending <- None
                            Some snapshot
                        | None ->
                            running <- false
                            completion.TrySetResult() |> ignore
                            None)

                match next with
                | Some(operationId, snapshot) ->
                    let result =
                        try
                            save snapshot
                        with error ->
                            Error error.Message

                    let active = lock gate (fun () -> not closed)

                    // The host callback may acquire its own state lock. Never call it
                    // under this gate, since the host also calls TrySave under that lock.
                    if active then
                        try
                            completed operationId result
                        with error ->
                            Trace.TraceError("Preference completion callback failed: {0}", error)
                | None -> continueSaving <- false
        with error ->
            Trace.TraceError("Preference save worker failed: {0}", error)

            lock gate (fun () ->
                running <- false
                completion.TrySetResult() |> ignore)

    member _.TrySave(operationId: string, snapshot: 'preferences) =
        let accepted, startWorker =
            lock gate (fun () ->
                if closed then
                    false, false
                else
                    pending <- Some(operationId, snapshot)

                    if running then
                        true, false
                    else
                        running <- true
                        completion <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                        true, true)

        if startWorker then
            // A save may block before returning, so it never starts on the input thread.
            Task.Run(fun () -> drain ()) |> ignore

        accepted

    /// Completes when the current save worker exits, or immediately on Close.
    /// It does not mean an uncancellable write has finished after Close.
    member _.Completion = lock gate (fun () -> completion.Task)

    member _.Close() =
        lock gate (fun () ->
            closed <- true
            pending <- None
            completion.TrySetResult() |> ignore)

    interface IDisposable with
        member this.Dispose() = this.Close()

/// Runs at most one clipboard helper. Clipboard I/O cannot always be cancelled, so Close
/// does not wait for the helper before terminal recovery. The host must reject a callback racing
/// with Close by checking its stopped state and the supplied operation/owner identity.
type SingleFlightClipboard
    (copyText: string -> Result<unit, string>, completed: string -> string -> Result<unit, string> -> unit) =
    let gate = obj ()
    let mutable busy = false
    let mutable closed = false
    let mutable completion: Task = Task.CompletedTask

    member _.TryCopy(operationId: string, owner: string, text: string) =
        let accepted =
            lock gate (fun () ->
                if busy || closed then
                    None
                else
                    busy <- true

                    let doneCopy =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    completion <- doneCopy.Task
                    Some doneCopy)

        match accepted with
        | Some doneCopy ->
            Task.Run(fun () ->
                try
                    let shouldCopy = lock gate (fun () -> not closed)

                    if shouldCopy then
                        let result =
                            try
                                copyText text
                            with error ->
                                Error error.Message

                        let active =
                            lock gate (fun () ->
                                busy <- false
                                not closed)

                        if active then
                            try
                                completed operationId owner result
                            with error ->
                                Trace.TraceError("Clipboard completion callback failed: {0}", error)
                    else
                        lock gate (fun () -> busy <- false)
                finally
                    doneCopy.TrySetResult() |> ignore)
            |> ignore

            true
        | None -> false

    member _.Completion = lock gate (fun () -> completion)

    member _.Close() = lock gate (fun () -> closed <- true)

    interface IDisposable with
        member this.Dispose() = this.Close()
