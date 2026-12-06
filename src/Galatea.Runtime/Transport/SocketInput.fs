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

module internal SocketInput =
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

    type SocketTransport internal (directory: string, maximumClients: int, ready: unit -> unit, admissions: Admissions)
        =
        let instance = Guid.NewGuid().ToString("N")
        let publications = Publications()
        let lifecycle = Lock()

        let listener =
            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        let shutdown = new CancellationTokenSource()

        let clients = Dictionary<ClientOutput, string option * ChannelSubscription>()

        let subscribing =
            Dictionary<GroupRequest, ChannelSubscription>(HashIdentity.Reference)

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
            let session = NotificationRouting.detailSession notification
            let channel = NotificationRouting.detailChannel notification
            let line = lazy (NotificationLine.encode notification)

            for KeyValue(writer, (selectedSession, selectedChannel)) in clients do
                if session.IsNone || selectedSession = session then
                    if channel.IsSome && selectedChannel.Target = channel then
                        selectedChannel.Publish(notification, line.Value)
                    elif channel.IsNone || NotificationRouting.isGroupDeletion notification then
                        writer.Post line.Value

        let serve (handlers: ClientHandlers) (socket: Socket) cancellation =
            task {
                use stream = new NetworkStream(socket, ownsSocket = true)
                use output = new BufferedStream(stream, 4096)

                let writer =
                    new ClientOutput(output, ClientTransports.outputBytes, socket.Dispose, CancellationToken.None)

                use _writer = writer :> IAsyncDisposable

                use connection =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, writer.Cancellation)

                use sideQuestionLifetime =
                    CancellationTokenSource.CreateLinkedTokenSource cancellation

                let token = connection.Token

                let send = NotificationLine.encode >> writer.Post

                let subscription = ChannelSubscription(writer.Post, writer.Disconnect)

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

                let respond request (token: CancellationToken) =
                    task {
                        try
                            match request with
                            | Request.Group(_, (GroupRequest.Subscribe target as command)) ->
                                publications.Run(fun () ->
                                    subscribing.Add(command, subscription)
                                    subscription.Start target)
                            | _ -> ()

                            let! response =
                                task {
                                    try
                                        return! handlers.request request token
                                    finally
                                        match request with
                                        | Request.Group(_, (GroupRequest.Subscribe _ as command)) ->
                                            publications.Run(fun () -> subscribing.Remove command |> ignore)
                                        | _ -> ()
                                }

                            match request, response with
                            | Request.Group(_, GroupRequest.Subscribe _), _ ->
                                publications.Run(fun () ->
                                    subscription.Complete(response, NotificationLine.encode response))
                            | _, ServerFrame.Reply(HostReply.Subscribed(_, target)) ->
                                let register detail =
                                    publications.Run(fun () ->
                                        let _, channel = clients[writer]
                                        clients[writer] <- target, channel
                                        send response
                                        detail |> Option.iter (HostEvent.Session >> ServerFrame.Event >> send))

                                match target with
                                | Some id -> handlers.withSessionDetail (id, register)
                                | None -> register None
                            | _, ServerFrame.Reply(HostReply.Quitting _) ->
                                publications.Run(fun () ->
                                    send response
                                    publish (ServerFrame.Event HostEvent.Stopping))

                                handlers.stop ()
                            | _ -> send response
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

                let sideQuestions = SideQuestionRequests()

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
                                            if
                                                not (
                                                    sideQuestions.TryStart(fun () ->
                                                        respond request sideQuestionLifetime.Token)
                                                )
                                            then
                                                send (SideQuestionRequests.Busy request)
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
                            clients.Add(writer, (None, subscription)))

                        let processing = dispatch ()
                        do! receive ()
                        requests.Writer.TryComplete() |> ignore
                        // Join side requests after the receiver stops accepting input.
                        do! sideQuestionLifetime.CancelAsync()
                        do! processing
                        do! sideQuestions.Complete()
                        do! writer.Complete()
                    with
                    | :? SqliteException as failure -> fail handlers failure
                    // boundary: A snapshot or output failure ends this client's stream.
                    | _ -> writer.Disconnect()
                finally
                    publications.Run(fun () -> clients.Remove writer |> ignore)
            }

        let accept handlers cancellation =
            task {
                use linked =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                let token = linked.Token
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
                    let stopping = linked.CancelAsync()
                    let clients = Task.WhenAll(active |> Seq.map (fun (_, _, client) -> client))
                    do! Task.WhenAll(stopping, clients)
                finally
                    for _, stop, _ in active do
                        stop.Dispose()

                if fatal.Task.IsCompletedSuccessfully then
                    ExceptionDispatchInfo.Throw fatal.Task.Result

                failure |> Option.iter ExceptionDispatchInfo.Throw
            }

        let run handlers (cancellation: CancellationToken) =
            task {
                try
                    cancellation.ThrowIfCancellationRequested()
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
                                do! accept handlers cancellation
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

        member _.CaptureGroupSnapshot command =
            publications.Run(fun () ->
                match subscribing.TryGetValue command with
                | true, subscription -> subscription.SnapshotCaptured()
                | _ -> ())

        member _.Instance = instance

        member _.Clients =
            let count, _, _ = admissions.Snapshot()
            count

        member _.PublishPrepared prepare =
            publications.Run(fun () -> prepare () |> List.iter publish)

        member _.Publish notification =
            publications.Run(fun () -> publish notification)

        member _.Run(handlers, cancellation) =
            Galatea.Sync.withLock lifecycle (fun () ->
                ObjectDisposedException.ThrowIf(disposed, listener)

                if started then
                    invalidOp "The host socket transport has already started."

                started <- true)

            run handlers cancellation

        member _.Complete() = complete.Value

        interface IDisposable with
            member _.Dispose() = dispose.Value.GetAwaiter().GetResult()

        interface IAsyncDisposable with
            member _.DisposeAsync() = ValueTask(dispose.Value)

    let create directory maximumClients ready =
        new SocketTransport(directory, maximumClients, ready, Admissions())
