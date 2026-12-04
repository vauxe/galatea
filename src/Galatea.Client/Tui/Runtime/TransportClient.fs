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

/// Owns transport identity and admission on the UI loop. Workers post results tagged by connection generation.
type internal TransportClient
    (
        initialConnection: IClientConnection,
        enqueue: (unit -> unit) -> Task<unit>,
        invoke: (unit -> unit) -> Task<unit>,
        post: ClientEvent -> unit,
        cancellation: CancellationToken
    ) =
    let reconnect = new SemaphoreSlim(0, 1)
    let mutable connection = initialConnection
    let mutable generation = 0L
    let mutable sender: OrderedConnectionSender<IClientConnection> option = None
    let pending = ResizeArray<Task>()
    let mutable abandoned: Task option = None

    let track (work: Task) =
        pending.RemoveAll(fun task -> task.IsCompletedSuccessfully || task.IsCanceled)
        |> ignore

        pending.Add work

    let isCurrent source = source = generation && sender.IsSome

    let disconnect source detail =
        if isCurrent source then
            sender |> Option.iter _.Close()
            sender <- None
            // Closing wakes the reader. In-flight mutations are admission-unknown.
            task { do! connection.Close() } |> track
            post (ClientEvent.Disconnected detail)

    let startSender () =
        let source = generation

        let writer =
            new OrderedConnectionSender<IClientConnection>(
                connection,
                (fun current request token -> current.Send(request, token)),
                (fun _ _ result ->
                    enqueue (fun () ->
                        if isCurrent source then
                            match result with
                            | SendOutcome.Sent -> ()
                            | SendOutcome.Problem problem -> post (ClientEvent.Received(ServerFrame.Problem problem))
                            | SendOutcome.TimedOut -> disconnect source "Sending timed out before confirmation."
                            | SendOutcome.Failed error -> disconnect source error.Message)),
                128,
                TimeSpan.FromSeconds 10.,
                cancellation
            )

        task {
            try
                do! writer.Completion
            // boundary: A failed sender reports the fault through this connection's UI callback.
            with error ->
                do!
                    enqueue (fun () ->
                        disconnect source ("Couldn't send to Galatea. " + error.GetBaseException().Message))
        }
        |> track

        sender <- Some writer

    let read current source =
        task {
            try
                let mutable reading = true

                while reading && not cancellation.IsCancellationRequested do
                    let! packet = (current: IClientConnection).Read cancellation

                    match packet with
                    | Some(Ok notification) ->
                        do!
                            enqueue (fun () ->
                                if isCurrent source then
                                    post (ClientEvent.Received notification))
                    | Some(Error(ClientReadError.InvalidReply(id, reason))) ->
                        do!
                            enqueue (fun () ->
                                if isCurrent source then
                                    post (ClientEvent.InvalidReply(id, reason)))
                    | Some(Error(ClientReadError.Connection detail)) ->
                        do! enqueue (fun () -> disconnect source detail)
                        reading <- false
                    | None ->
                        do! enqueue (fun () -> disconnect source "The connection closed.")
                        reading <- false
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
            // boundary: A failed read retires its connection and lets the client reconnect.
            | error -> do! enqueue (fun () -> disconnect source error.Message)
        }

    let notice detail =
        enqueue (fun () -> post (ClientEvent.ReconnectFailed detail))

    let install next source =
        task {
            // Cancellation can end the wait while the queued UI callback is starting.
            // Exactly one side takes ownership of the new connection.
            let mutable transfer = 0

            try
                do!
                    invoke (fun () ->
                        if Interlocked.CompareExchange(&transfer, 1, 0) = 0 then
                            connection <- next
                            generation <- source
                            startSender ()
                            post ClientEvent.Reconnected
                            post ClientEvent.LoadConfiguration)
            finally
                if Interlocked.CompareExchange(&transfer, 2, 0) = 0 then
                    // Close off-loop and join from Close after the receive loop has ended.
                    abandoned <- Some(task { do! next.Close() })
        }

    member _.Start() = startSender ()

    member _.Generation = generation
    member _.IsCurrent(source) = isCurrent source
    member _.Disconnect(source, detail) = disconnect source detail

    member _.TrySend(request) =
        sender |> Option.exists (fun writer -> writer.TrySend request)

    // Host shutdown uses the captured transport independently of ordinary queue admission.
    member _.ShutdownSender(request) =
        let current = connection
        fun token -> current.Send(request, token)

    member _.Finish(source) =
        if isCurrent source then
            sender |> Option.map _.Finish() |> Option.defaultValue Task.CompletedTask
        else
            Task.CompletedTask

    member _.Reconnect() =
        if reconnect.CurrentCount = 0 then
            reconnect.Release() |> ignore

    member _.Receive() =
        task {
            let mutable current = initialConnection
            let mutable source = 0L

            while not cancellation.IsCancellationRequested do
                do! read current source
                let mutable connected = false

                while not connected && not cancellation.IsCancellationRequested do
                    do! reconnect.WaitAsync cancellation

                    try
                        match! current.Reconnect cancellation with
                        | Error detail -> do! notice detail
                        | Ok next ->
                            let nextGeneration = source + 1L
                            do! install next nextGeneration
                            current <- next
                            source <- nextGeneration
                            connected <- true
                    with
                    | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
                    // boundary: A failed reconnect attempt leaves the reconnect loop available for another request.
                    | error -> do! notice error.Message
        }

    member _.StopSending() = sender |> Option.iter _.Close()

    member _.Close() : Task =
        task {
            use _wake = reconnect

            if sender.IsSome && not (obj.ReferenceEquals(connection, initialConnection)) then
                task { do! connection.Close() } |> track

            do! Task.WhenAll(Seq.append pending (Option.toList abandoned))
        }
