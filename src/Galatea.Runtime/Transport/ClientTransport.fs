namespace Galatea.App.Transport


open System
open System.IO
open System.Runtime.ExceptionServices
open Galatea.App.Common
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

[<NoEquality; NoComparison>]
type internal ClientHandlers =
    {
        request: Request -> CancellationToken -> Task<ServerFrame>
        failed: exn -> unit
        stop: unit -> unit
        /// Invokes registration with the target's ordered Session baseline.
        withSessionDetail: string * (SessionDetail option -> unit) -> unit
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
            | :? Microsoft.Data.Sqlite.SqliteException as failure ->
                ExceptionDispatchInfo.Throw failure
                return raise failure
            | :? OperationCanceledException as failure when cancellation.IsCancellationRequested ->
                ExceptionDispatchInfo.Throw failure
                return raise failure
            // boundary: One request's unexpected fault answers that request; the shared host keeps serving.
            | failure ->
                return problem ProblemCode.Internal ("The host could not complete the request: " + failure.Message)
        }

type internal SideQuestionRequests() =
    let gate = Lock()
    let active = ResizeArray<Task>()
    let mutable closed = false

    member _.TryStart(start: unit -> Task<unit>) =
        let completion =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let admitted =
            Galatea.Sync.withLock gate (fun () ->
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
        Galatea.Sync.withLock gate (fun () ->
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

[<NoComparison>]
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

    let gate = Lock()
    let stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
    let mutable queued = 0L
    let mutable ended = false

    let endQueue () =
        ended <- true
        queue.Writer.TryComplete() |> ignore

    let observeFault (pending: Task) =
        pending.ContinueWith(
            (fun (failed: Task) -> failed.Exception |> ignore),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted
            ||| TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    let disconnect =
        lazy
            (Galatea.Sync.withLock gate endQueue

             let stopped =
                 Task.Run(
                     Func<Task>(fun () ->
                         task {
                             try
                                 do! stop.CancelAsync()
                             finally
                                 close ()
                         })
                 )

             // Publication only signals disconnect. The connection owner also joins its result.
             observeFault stopped

             stopped)

    let enqueue (line: NotificationLine) =
        let bytes = int64 line.bytes.Length

        let overflow =
            Galatea.Sync.withLock gate (fun () ->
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
            disconnect.Value |> ignore

    let pump =
        task {
            let mutable pending = Task.CompletedTask

            try
                let mutable reading = true

                while reading do
                    let! available = queue.Reader.WaitToReadAsync(stop.Token)

                    if not available then
                        reading <- false
                    else
                        let mutable count = 0
                        let mutable bytes = 0L
                        let timeout = TimeSpan.FromSeconds 10.

                        while count < 32 do
                            match queue.Reader.TryRead() with
                            | true, item ->
                                let write = output.WriteAsync(item.bytes, stop.Token)

                                if write.IsCompletedSuccessfully then
                                    write.GetAwaiter().GetResult()
                                else
                                    pending <- write.AsTask()
                                    do! pending.WaitAsync(timeout, stop.Token)

                                count <- count + 1
                                bytes <- bytes + int64 item.bytes.Length
                            | false, _ -> count <- 32

                        pending <- output.FlushAsync(stop.Token)
                        do! pending.WaitAsync(timeout, stop.Token)
                        Galatea.Sync.withLock gate (fun () -> queued <- queued - bytes)
            with
            | :? OperationCanceledException -> observeFault pending
            | :? IOException
            | :? System.Net.Sockets.SocketException
            | :? ObjectDisposedException
            | :? TimeoutException ->
                observeFault pending
                disconnect.Value |> ignore
        }

    let join () = Task.WhenAll(disconnect.Value, pump)

    let dispose =
        lazy
            (task {
                try
                    do! join ()
                finally
                    stop.Dispose()
            }
            :> Task)

    member _.Cancellation = stop.Token

    /// Publication ends admission immediately. The connection owner joins teardown.
    member _.Post(line: NotificationLine) = enqueue line

    member _.Disconnect() = disconnect.Value |> ignore

    member _.Complete() =
        task {
            Galatea.Sync.withLock gate endQueue

            try
                do! pump.WaitAsync(TimeSpan.FromSeconds 10.)
            with :? TimeoutException ->
                do! join ()
        }

    interface IDisposable with
        member _.Dispose() = dispose.Value.GetAwaiter().GetResult()

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(dispose.Value)

module internal ClientTransports =
    let outputBytes = 8L * 1024L * 1024L

// The transport's publication gate owns registration and the bounded snapshot handoff.
type internal ChannelSubscription(send: NotificationLine -> unit, close: unit -> unit) =
    let pending = ResizeArray<struct (NotificationLine * string option * bool)>()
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
            let size = frame.sourceBytes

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
