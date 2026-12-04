namespace Galatea.App.Transport


open System
open System.IO
open Galatea.App.Common
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

type internal ClientHandlers =
    {
        request: Request -> CancellationToken -> Task<ServerFrame>
        failed: exn -> unit
        stop: unit -> unit
        /// Reads in-memory state under the transport's publication gate.
        sessionDetail: string -> SessionDetail option
        snapshots: unit -> ServerFrame list
    }

module internal ClientHandlers =
    /// Applies the host fault policy to one request. Expected refusals and unexpected handler
    /// faults answer that request with a problem; only a storage failure (SqliteException) or the request's own
    /// cancellation escapes, so the caller can stop the host or drop the response.
    let respond handle request (cancellation: CancellationToken) =
        task {
            let problem code text =
                ServerFrame.Problem
                    {
                        owner = ProblemOwner.Request(Request.id request)
                        code = code
                        text = text
                    }

            try
                match! handle request cancellation with
                | Ok notification -> return notification
                | Error detail -> return problem ProblemCode.Refused detail
            with
            | :? Microsoft.Data.Sqlite.SqliteException as failure -> return raise failure
            | :? OperationCanceledException as failure when cancellation.IsCancellationRequested -> return raise failure
            // boundary: One request's unexpected fault answers that request; the shared host keeps serving.
            | failure ->
                return problem ProblemCode.Internal ("The host could not complete the request: " + failure.Message)
        }

type internal SideQuestionRequests() =
    let gate = obj ()
    let active = ResizeArray<Task>()
    let mutable closed = false

    member _.TryStart(start: unit -> Task<unit>) =
        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let admitted =
            lock gate (fun () ->
                active.RemoveAll(_.IsCompleted) |> ignore

                if closed || active.Count >= 8 then
                    false
                else
                    active.Add completion.Task
                    true)

        if admitted then
            try
                let running = start ()

                running.ContinueWith(
                    (fun (finished: Task<unit>) -> completion.SetFromTask finished),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                )
                |> ignore
            with error ->
                completion.TrySetException error |> ignore
                reraise ()

        admitted

    member _.Complete() =
        lock gate (fun () ->
            closed <- true
            Task.WhenAll(active.ToArray()))

    static member Busy request =
        ServerFrame.Problem
            {
                owner = ProblemOwner.Request(Request.id request)
                code = ProblemCode.Unavailable
                text =
                    match request with
                    | Request.Settings(_, SettingsRequest.AvailableModels _) ->
                        "This connection has too many pending requests."
                    | _ -> "This connection has too many pending side questions."
            }

type internal ClientTransport =
    inherit IDisposable
    abstract Instance: string
    abstract Mode: HostMode
    /// Admitted clients, including connections whose requests or output are still cleaning up.
    abstract Clients: int
    abstract ReadPublication<'T> : (unit -> 'T) -> 'T
    abstract PublishPrepared: (unit -> ServerFrame list) -> unit
    abstract Publish: ServerFrame -> unit
    /// The client outcome, or Ok when a shared host stops serving.
    abstract Run: ClientHandlers * CancellationToken -> Task<Result<unit, string>>
    abstract Complete: unit -> Task<unit>

module internal NotificationRouting =
    let detailSession =
        function
        | ServerFrame.Event(HostEvent.TurnFinished(session, _))
        | ServerFrame.Event(HostEvent.Delta(session, _, _, _)) -> Some session
        | ServerFrame.Event(HostEvent.Message message) -> Some message.session
        | ServerFrame.Event(HostEvent.Task task) -> Some task.session
        | ServerFrame.Event(HostEvent.Session detail) -> Some detail.session
        | ServerFrame.Problem problem -> problem.session
        | _ -> None

    let detailChannel =
        function
        | ServerFrame.Event(HostEvent.GroupDelta(channel, _, _, _))
        | ServerFrame.Event(HostEvent.GroupMessage(channel, _, _, _))
        | ServerFrame.Event(HostEvent.GroupDeleted channel) -> Some channel
        | ServerFrame.Event(HostEvent.GroupUpdated snapshot) -> Some snapshot.group_id
        | _ -> None


    let isGroupDeletion =
        function
        | ServerFrame.Event(HostEvent.GroupDeleted _) -> true
        | _ -> false

type internal NotificationLine =
    {
        bytes: ReadOnlyMemory<byte>
        /// Snapshot handoff charges the original event, including the delimiter, even for a size refusal.
        sourceBytes: int64
    }

module internal NotificationLine =
    let encode notification =
        let json = JsonCodec.encodeToMemory FrameCodec.server notification

        let payload =
            if json.Length <= ClientLimits.maxObjectUtf8Bytes then
                json
            else
                JsonCodec.encodeToMemory
                    FrameCodec.server
                    (ServerFrame.Problem
                        {
                            owner = ProblemOwner.ofRequest (Response.requestId notification)
                            code = ProblemCode.TooLarge
                            text = "ServerFrame exceeds the client line limit; narrow or page the query."
                        })

        let bytes = GC.AllocateUninitializedArray<byte>(payload.Length + 1)
        payload.Span.CopyTo(bytes)
        bytes[payload.Length] <- 10uy

        {
            bytes = ReadOnlyMemory bytes
            sourceBytes = int64 json.Length + 1L
        }

// Only this writer touches the connection's output. Producers never wait for
// a client; a full queue closes that connection.
type internal ClientOutput(output: Stream, maximumBytes: int64, close: unit -> unit, cancellation: CancellationToken) =
    let queue =
        Channel.CreateUnbounded<NotificationLine>(UnboundedChannelOptions(SingleReader = true))

    let gate = obj ()
    let stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
    let mutable queued = 0L
    let mutable ended = false
    let mutable cleanup: Task option = None

    let endQueue () =
        ended <- true
        queue.Writer.TryComplete() |> ignore

    let disconnect background =
        let pending, first =
            lock gate (fun () ->
                match cleanup with
                | Some pending -> pending, false
                | None ->
                    endQueue ()

                    let pending =
                        new Task(fun () ->
                            try
                                stop.Cancel()
                            finally
                                close ())

                    cleanup <- Some pending
                    pending, true)

        if first then
            if background then
                pending.Start(TaskScheduler.Default)
            else
                pending.RunSynchronously(TaskScheduler.Default)

        pending

    let enqueue background (line: NotificationLine) =
        let bytes = int64 line.bytes.Length

        let overflow =
            lock gate (fun () ->
                if ended then
                    false
                elif bytes > maximumBytes - queued then
                    endQueue ()
                    true
                else
                    queued <- queued + bytes
                    queue.Writer.TryWrite(line) |> ignore
                    false)

        if overflow then
            disconnect background
        else
            Task.CompletedTask

    let pump =
        task {
            try
                let mutable reading = true

                while reading do
                    let! available = queue.Reader.WaitToReadAsync(stop.Token)

                    if not available then
                        reading <- false
                    else
                        let mutable item = Unchecked.defaultof<NotificationLine>

                        let mutable count = 0
                        let mutable bytes = 0L
                        let timeout = TimeSpan.FromSeconds 10.

                        while count < 32 && queue.Reader.TryRead(&item) do
                            let write = output.WriteAsync(item.bytes, stop.Token)

                            do! write.AsTask().WaitAsync(timeout, stop.Token)

                            count <- count + 1
                            bytes <- bytes + int64 item.bytes.Length

                        do! output.FlushAsync(stop.Token).WaitAsync(timeout, stop.Token)
                        lock gate (fun () -> queued <- queued - bytes)
            with
            | :? OperationCanceledException -> ()
            | :? IOException
            | :? System.Net.Sockets.SocketException
            | :? ObjectDisposedException
            | :? TimeoutException -> disconnect true |> ignore
        }

    member _.Cancellation = stop.Token

    /// Queues one line from `NotificationLine.encode`.
    member _.Send(line: NotificationLine) =
        (enqueue false line).GetAwaiter().GetResult()

    /// Publication ends admission immediately. The connection owner joins teardown.
    member _.Post(line: NotificationLine) = enqueue true line |> ignore


    member _.Disconnect() = disconnect true |> ignore

    member _.Complete() =
        task {
            lock gate (fun () ->
                ended <- true
                queue.Writer.TryComplete() |> ignore)

            try
                do! pump.WaitAsync(TimeSpan.FromSeconds 10.)
            with :? TimeoutException ->
                do! disconnect true
                do! pump
        }

    interface IDisposable with
        member _.Dispose() =
            try
                (disconnect false).GetAwaiter().GetResult()
            finally
                stop.Dispose()

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    try
                        do! disconnect true
                        do! pump
                    finally
                        stop.Dispose()
                }
            )

module internal ClientTransports =
    let outputBytes = 8L * 1024L * 1024L

// The transport's publication gate owns registration and the bounded snapshot handoff.
type internal ChannelSubscription<'Frame>(send: 'Frame -> unit, size: 'Frame -> int64, close: unit -> unit) =
    let pending = ResizeArray<struct ('Frame * string option * bool)>()
    let mutable target: string option = None
    let mutable captured = 0
    let mutable capturing = false
    let mutable bytes = 0L

    member _.Target = target

    member _.Start channel =
        target <- channel
        captured <- 0
        capturing <- true
        pending.Clear()
        bytes <- 0L

    member _.Publish(notification, frame) =
        if capturing then
            let size = size frame

            if size > ClientTransports.outputBytes - bytes then
                pending.Clear()
                target <- None
                capturing <- false
                bytes <- 0L
                close ()
            else
                bytes <- bytes + size

                let update =
                    match notification with
                    | ServerFrame.Event(HostEvent.GroupUpdated _) -> true
                    | _ -> false

                pending.Add(struct (frame, NotificationRouting.detailChannel notification, update))
        else
            send frame

    member _.SnapshotCaptured() = captured <- pending.Count

    member _.Complete(response, frame) =
        target <-
            match response with
            | ServerFrame.Reply(HostReply.Group(_, GroupReply.Subscribed snapshot)) ->
                snapshot |> Option.map (fun value -> value.group_id)
            | _ -> None

        capturing <- false
        send frame

        for i in 0 .. pending.Count - 1 do
            let struct (event, channel, update) = pending[i]

            if channel = target && not (update && i < captured) then
                send event

        pending.Clear()
        bytes <- 0L

/// The backend orders this marker with Group event preparation. A decoded request belongs to one connection.
type internal GroupSnapshotBoundary =
    abstract Captured: GroupRequest -> unit
