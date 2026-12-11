namespace Galatea.App.Transport

open System
open System.Collections.Generic
open System.IO
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Galatea.App.Common
open Galatea.Protocol

[<NoEquality; NoComparison>]
type internal ClientHandlers =
    {
        request: Request -> CancellationToken -> Task<ServerFrame>
        failed: exn -> unit
        stop: unit -> unit
        sessionSnapshot: Request -> string option -> string option * SessionDetail option
        groupSnapshot: string option -> Result<GroupSnapshot option, string>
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

    let detailGroup =
        function
        | ServerFrame.Event(HostEvent.GroupMessage message) -> Some message.group_id
        | ServerFrame.Event(HostEvent.GroupUpdated snapshot) -> Some snapshot.group_id
        // Deletion invalidates cached Groups even when they are no longer selected.
        | _ -> None

[<NoComparison>]
type internal NotificationLine = { bytes: ReadOnlyMemory<byte> }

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

        { bytes = ReadOnlyMemory bytes }

// Only this writer touches the connection's output. Producers never wait for
// a client; a full queue closes that connection.
type internal ClientOutput(output: Stream, maximumBytes: int64, close: unit -> unit) =
    let queue =
        Channel.CreateUnbounded<NotificationLine>(UnboundedChannelOptions(SingleReader = true))

    let gate = Lock()
    let stop = new CancellationTokenSource()
    let mutable queued = 0L
    let mutable ended = false

    let endQueue () =
        ended <- true
        queue.Writer.TryComplete() |> ignore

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
             Galatea.Agent.TaskSignal.observeFault stopped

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
            | :? OperationCanceledException -> Galatea.Agent.TaskSignal.observeFault pending
            | :? IOException
            | :? System.Net.Sockets.SocketException
            | :? ObjectDisposedException
            | :? TimeoutException ->
                Galatea.Agent.TaskSignal.observeFault pending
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

module internal SocketInput =
    let outputBytes = 8L * 1024L * 1024L

    module private Native =
        [<DllImport("libc")>]
        extern nativeint recv(SafeSocketHandle socket, byte& buffer, unativeint length, int flags)

    let private peekFlags =
        let dontWait = if OperatingSystem.IsMacOS() then 0x80 else 0x40
        0x2 ||| dontWait // MSG_PEEK | MSG_DONTWAIT

    let private peerClosed (socket: Socket) =
        try
            let mutable value = 0uy
            // A single peek distinguishes EOF from an idle socket even while its reader drains bytes.
            Native.recv (socket.SafeHandle, &value, 1un, peekFlags) = 0n
        with :? ObjectDisposedException ->
            true

    type Admissions() =
        let gate = Lock()
        let mutable count = 0
        let mutable accepting = true
        let mutable everAdmitted = false

        let mutable changed =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let signal () =
            let previous = changed
            changed <- TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            previous.SetResult()

        member _.TryAdmit() =
            Galatea.Sync.withLock gate (fun () ->
                if accepting then
                    count <- count + 1
                    everAdmitted <- true
                    signal ()
                    true
                else
                    false)

        member _.Release() =
            Galatea.Sync.withLock gate (fun () ->
                count <- count - 1
                signal ())

        member _.Snapshot() =
            Galatea.Sync.withLock gate (fun () -> count, everAdmitted, changed.Task)

        member _.TrySeal(observed: Task) =
            Galatea.Sync.withLock gate (fun () ->
                if accepting && count = 0 && observed = changed.Task then
                    accepting <- false
                    true
                else
                    false)

    type private Publications() =
        let queue =
            Channel.CreateBounded<unit -> unit>(BoundedChannelOptions(256, SingleReader = true))

        let reader = Lock()

        let drain untilReplied =
            let mutable reading = true

            while reading && not (untilReplied ()) do
                match queue.Reader.TryRead() with
                | true, action -> action ()
                | false, _ -> reading <- false

        member _.Run(action: unit -> 'T) =
            if reader.IsHeldByCurrentThread then
                action ()
            else
                let mutable reply = ValueNone

                let run () =
                    try
                        reply <- ValueSome(Ok(action ()))
                    // boundary: Return a publication failure to its submitting request and keep serving other clients.
                    with error ->
                        reply <- ValueSome(Error error)

                // Claim a FIFO position even when full. Reading promotes blocked writers in order.
                let written = queue.Writer.WriteAsync run
                Galatea.Sync.withLock reader (fun () -> drain (fun () -> reply.IsSome))

                // The reader either ran this command or sealed the queue and refused the write.
                if not written.IsCompleted then
                    invalidOp "A publication write remained pending after draining its queue."

                written.GetAwaiter().GetResult()

                match reply.Value with
                | Ok value -> value
                | Error failure ->
                    ExceptionDispatchInfo.Throw failure
                    raise failure

        member _.Complete() =
            Galatea.Sync.withLock reader (fun () ->
                queue.Writer.TryComplete() |> ignore
                drain (fun () -> false))

    type SocketTransport
        internal
        (
            directory: string,
            maximumClients: int,
            ready: unit -> unit,
            admissions: Admissions,
            cancellation: CancellationToken
        ) =
        let instance = Guid.NewGuid().ToString("N")
        let publications = Publications()
        let lifecycle = Lock()

        let listener =
            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        let shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

        let clients = Dictionary<ClientOutput, string option * string option>()
        let mutable revision = 0L

        let stamp (detail: SessionDetail) =
            revision <- revision + 1L
            { detail with revision = revision }

        let finished =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let fatal =
            TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable started = false
        let mutable disposed = false
        let cancel = lazy (shutdown.CancelAsync())

        let fail (handlers: ClientHandlers) failure =
            if fatal.TrySetResult failure then
                try
                    handlers.failed failure
                finally
                    cancel.Value |> ignore

        let publish notification =
            let notification =
                match notification with
                | ServerFrame.Event(HostEvent.Session detail) -> ServerFrame.Event(HostEvent.Session(stamp detail))
                | _ -> notification

            let session = NotificationRouting.detailSession notification
            let group = NotificationRouting.detailGroup notification
            let line = lazy (NotificationLine.encode notification)

            for KeyValue(writer, (selectedSession, selectedGroup)) in clients do
                if
                    (session.IsNone || selectedSession = session)
                    && (group.IsNone || selectedGroup = group)
                then
                    writer.Post line.Value

        let serve (handlers: ClientHandlers) (socket: Socket) cancellation =
            task {
                use stream = new NetworkStream(socket, ownsSocket = true)
                use output = new BufferedStream(stream, 4096)

                // The output pump drains replies after input cancellation and is joined before this connection exits.
                let writer = new ClientOutput(output, outputBytes, socket.Dispose)

                use _writer = writer :> IAsyncDisposable

                use connection =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, writer.Cancellation)

                use sideRequestLifetime =
                    CancellationTokenSource.CreateLinkedTokenSource cancellation

                let token = connection.Token

                let send = NotificationLine.encode >> writer.Post

                let problem code id text =
                    send (
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.ofRequest id
                                code = code
                                text = text
                            }
                    )

                let unavailable request =
                    problem
                        ProblemCode.Unavailable
                        (Some(Request.id request))
                        "The host stopped before answering the request."

                let snapshot id (token: CancellationToken) capture =
                    try
                        Some(capture ())
                    with
                    | :? SqliteException -> reraise ()
                    | :? OperationCanceledException when token.IsCancellationRequested -> reraise ()
                    // boundary: Snapshot faults answer the subscription request while the socket stays open.
                    | failure ->
                        problem
                            ProblemCode.Internal
                            (Some id)
                            ("The host could not complete the request: " + failure.Message)

                        None

                let respond request (token: CancellationToken) =
                    task {
                        try
                            match request with
                            | Request.SessionSubscription(id, target) ->
                                publications.Run(fun () ->
                                    snapshot id token (fun () -> handlers.sessionSnapshot request target)
                                    |> Option.iter (fun (target, detail) ->
                                        let _, group = clients[writer]
                                        clients[writer] <- target, group
                                        send (ServerFrame.Reply(id, HostReply.Subscribed(target)))

                                        detail
                                        |> Option.iter (stamp >> HostEvent.Session >> ServerFrame.Event >> send)))
                            | Request.Group(id, GroupRequest.Subscribe target) ->
                                publications.Run(fun () ->
                                    let session, _ = clients[writer]

                                    match snapshot id token (fun () -> handlers.groupSnapshot target) with
                                    | Some(Ok snapshot) ->
                                        clients[writer] <- session, (snapshot |> Option.map _.group_id)
                                        send (ServerFrame.Reply(id, HostReply.Group(GroupReply.Subscribed snapshot)))
                                    | Some(Error reason) ->
                                        clients[writer] <- session, None
                                        problem ProblemCode.Refused (Some id) reason
                                    | None -> ())
                            | _ ->
                                match! handlers.request request token with
                                | ServerFrame.Reply(_, HostReply.Quitting) as response ->
                                    publications.Run(fun () ->
                                        send response
                                        publish (ServerFrame.Event HostEvent.Stopping))

                                    handlers.stop ()
                                | response -> send response
                        with
                        | :? OperationCanceledException when token.IsCancellationRequested -> unavailable request
                        | :? SqliteException as failure ->
                            problem
                                ProblemCode.Internal
                                (Some(Request.id request))
                                "The host could not complete the request."

                            fail handlers failure
                        // boundary: An escaping handler fault ends this connection and cancels its reader.
                        | _ -> writer.Disconnect()
                    }

                // Keep ordinary requests ordered while allowing a shutdown request to interrupt them.
                let requests =
                    Channel.CreateBounded<Request>(BoundedChannelOptions(8, SingleReader = true, SingleWriter = true))

                let sideRequests = ResizeArray<Task>()

                let dispatch () =
                    task {
                        let mutable pending = true

                        while pending do
                            let! available = requests.Reader.WaitToReadAsync()
                            pending <- available

                            let mutable reading = available

                            while reading do
                                match requests.Reader.TryRead() with
                                | false, _ -> reading <- false
                                | true, request ->
                                    if token.IsCancellationRequested then
                                        unavailable request
                                    else
                                        match request with
                                        | Request.Btw _
                                        | Request.Settings(_, SettingsRequest.AvailableModels _) ->
                                            // Admission reserves the Session in order. The reply can arrive after later requests.
                                            sideRequests.RemoveAll(_.IsCompleted) |> ignore

                                            if sideRequests.Count < 8 then
                                                sideRequests.Add(respond request sideRequestLifetime.Token)
                                            else
                                                let text =
                                                    match request with
                                                    | Request.Btw _ ->
                                                        "This connection has too many pending side questions."
                                                    | _ -> "This connection has too many pending requests."

                                                problem ProblemCode.Unavailable (Some(Request.id request)) text
                                        | _ -> do! respond request token
                    }

                let receive () =
                    task {
                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                        try
                            let mutable reading = true

                            while reading && not token.IsCancellationRequested do
                                match! reader.Read token with
                                | None ->
                                    writer.Disconnect()
                                    reading <- false
                                | Some(Error detail) ->
                                    problem ProblemCode.InvalidRequest None detail
                                    reading <- false
                                | Some(Ok line) when String.IsNullOrWhiteSpace line -> ()
                                | Some(Ok line) ->
                                    match Protocol.decode ClientLimits.maxObjectUtf8Bytes line with
                                    | Error detail -> send (ServerFrame.Problem detail)
                                    | Ok(Request.QuitAgent _ as request) -> do! respond request token
                                    | Ok request ->
                                        try
                                            do! requests.Writer.WriteAsync(request, token)
                                        with :? OperationCanceledException when token.IsCancellationRequested ->
                                            unavailable request
                        with
                        | :? OperationCanceledException when token.IsCancellationRequested -> ()
                        // boundary: End this connection and join its dispatcher after a read or decode failure.
                        | _ -> writer.Disconnect()
                    }

                try
                    try
                        publications.Run(fun () ->
                            handlers.snapshots () |> List.iter send
                            clients.Add(writer, (None, None)))

                        let processing = dispatch ()
                        do! receive ()
                        requests.Writer.TryComplete() |> ignore
                        // Join side requests after the receiver stops accepting input.
                        do! sideRequestLifetime.CancelAsync()
                        do! processing
                        do! Task.WhenAll sideRequests
                        do! writer.Complete()
                    with
                    | :? SqliteException as failure -> fail handlers failure
                    // boundary: A snapshot or output failure ends this client's stream.
                    | _ -> writer.Disconnect()
                finally
                    publications.Run(fun () -> clients.Remove writer |> ignore)
            }

        let accept handlers =
            task {
                let token = shutdown.Token
                let active = ResizeArray<Socket * CancellationTokenSource * Task>()

                let prune () =
                    active.RemoveAll(fun (_, stop, client) ->
                        if client.IsCompleted then
                            stop.Dispose()
                            true
                        else
                            false)
                    |> ignore

                let makeRoom () =
                    task {
                        prune ()

                        if active.Count >= maximumClients then
                            match active |> Seq.tryFind (fun (client, _, _) -> peerClosed client) with
                            | Some(_, stop, client) ->
                                do! stop.CancelAsync()
                                do! client.WaitAsync token
                                prune ()
                            | None -> ()
                    }

                let serveClient (socket: Socket) stop =
                    task {
                        try
                            use client = socket

                            try
                                do! serve handlers client stop
                            with
                            | :? SocketException
                            | :? IOException
                            | :? ObjectDisposedException -> ()
                            // boundary: Unexpected client teardown faults stop the listener before the task is pruned.
                            | failure -> fail handlers failure
                        finally
                            admissions.Release()
                    }

                let reject =
                    ServerFrame.Problem
                        {
                            owner = ProblemOwner.Host
                            code = ProblemCode.Unavailable
                            text = "The shared host has too many clients."
                        }
                    |> NotificationLine.encode

                let rejectCapacity (socket: Socket) =
                    try
                        socket.Blocking <- false
                        socket.Send(reject.bytes.Span, SocketFlags.None) |> ignore
                    with :? SocketException ->
                        ()

                let! failure =
                    task {
                        try
                            while not token.IsCancellationRequested do
                                let! socket = listener.AcceptAsync token
                                let mutable admitted = false

                                try
                                    if not (peerClosed socket) then
                                        do! makeRoom ()

                                        if
                                            active.Count < maximumClients
                                            && not token.IsCancellationRequested
                                            && admissions.TryAdmit()
                                        then
                                            let stop = CancellationTokenSource.CreateLinkedTokenSource token

                                            active.Add(
                                                socket,
                                                stop,
                                                Task.Run(Func<Task>(fun () -> serveClient socket stop.Token))
                                            )

                                            admitted <- true
                                        elif active.Count >= maximumClients && not token.IsCancellationRequested then
                                            rejectCapacity socket
                                finally
                                    if not admitted then
                                        socket.Dispose()

                            return None
                        with
                        | :? OperationCanceledException when token.IsCancellationRequested -> return None
                        // boundary: Join client connections before propagating a listener failure.
                        | failure -> return Some failure
                    }

                try
                    let stopping = cancel.Value
                    let clients = Task.WhenAll(active |> Seq.map (fun (_, _, client) -> client))
                    do! Task.WhenAll(stopping, clients)
                finally
                    for _, stop, _ in active do
                        stop.Dispose()

                if fatal.Task.IsCompletedSuccessfully then
                    ExceptionDispatchInfo.Throw fatal.Task.Result

                failure |> Option.iter ExceptionDispatchInfo.Throw
            }

        let run handlers =
            task {
                try
                    shutdown.Token.ThrowIfCancellationRequested()

                    match BackendDiscovery.prepareSocket directory with
                    | Error detail -> return Error detail
                    | Ok path ->
                        match BackendDiscovery.prepareSocketStaging path with
                        | Error detail -> return Error detail
                        | Ok staging ->
                            let mutable published = false

                            try
                                listener.Bind(UnixDomainSocketEndPoint staging)
                                File.SetUnixFileMode(staging, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                // Discovery probes can queue ahead of clients before accept runs.
                                listener.Listen(max 16 maximumClients)
                                File.Move(staging, path, overwrite = true)
                                published <- true
                                ready ()
                                do! accept handlers
                                return Ok()
                            finally
                                listener.Dispose()
                                File.Delete(if published then path else staging)
                finally
                    listener.Dispose()
                    finished.TrySetResult() |> ignore
            }

        let complete =
            lazy
                (task {
                    let running = Galatea.Sync.withLock lifecycle (fun () -> started)

                    let stopped =
                        if running then
                            finished.Task :> Task
                        else
                            Task.CompletedTask

                    do! Task.WhenAll(cancel.Value, stopped)
                }
                :> Task)

        let dispose =
            lazy
                (task {
                    let stopped =
                        Galatea.Sync.withLock lifecycle (fun () ->
                            disposed <- true

                            if started then
                                finished.Task :> Task
                            else
                                Task.CompletedTask)

                    try
                        do! Task.WhenAll(complete.Value, stopped)
                    finally
                        listener.Dispose()
                        shutdown.Dispose()
                        publications.Complete()
                }
                :> Task)

        member _.Instance = instance

        member _.Clients =
            let count, _, _ = admissions.Snapshot()
            count

        member _.Order action = publications.Run action

        member _.ReadDetail read =
            publications.Run(fun () -> read () |> Option.map stamp)

        member _.Publish notification =
            publications.Run(fun () -> publish notification)

        member _.Run handlers =
            Galatea.Sync.withLock lifecycle (fun () ->
                ObjectDisposedException.ThrowIf(disposed, listener)

                if started then
                    invalidOp "The host socket transport has already started."

                started <- true)

            run handlers

        member _.Complete() = complete.Value

        interface IDisposable with
            member _.Dispose() = dispose.Value.GetAwaiter().GetResult()

        interface IAsyncDisposable with
            member _.DisposeAsync() = ValueTask(dispose.Value)

    let create directory maximumClients ready cancellation =
        new SocketTransport(directory, maximumClients, ready, Admissions(), cancellation)
