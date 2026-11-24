namespace Galatea.App.Transport

open System
open System.Collections.Generic
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Galatea.App.Common
open Galatea.Protocol

module internal SocketInput =
    type private SocketTransport(directory: string, maximumClients: int, ready: unit -> unit) =
        let instance = Guid.NewGuid().ToString("N")
        let publicationGate = obj ()
        let lifecycle = obj ()

        let listener =
            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        let shutdown = new CancellationTokenSource()
        let clients = Dictionary<ClientOutput, string option * string option>()

        let finished =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let fatal =
            TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable started = false
        let mutable disposed = false

        let fail (handlers: ClientHandlers) failure =
            if fatal.TrySetResult failure then
                handlers.failed failure
                shutdown.Cancel()

        let publish notification =
            let session = NotificationRouting.detailSession notification
            let channel = NotificationRouting.detailChannel notification
            let line = lazy (NotificationLine.encode notification)

            lock publicationGate (fun () ->
                for KeyValue(writer, (selectedSession, selectedChannel)) in clients do
                    if
                        (session.IsNone || selectedSession = session)
                        && (channel.IsNone || selectedChannel = channel)
                    then
                        writer.Send line.Value)

        let serve (handlers: ClientHandlers) (socket: Socket) cancellation =
            task {
                use stream = new NetworkStream(socket, ownsSocket = true)
                use output = new StreamWriter(stream, UTF8Encoding(false), 4096, leaveOpen = true)
                output.NewLine <- "\n"

                use writer =
                    new ClientOutput(output, ClientTransports.outputBytes, socket.Dispose, CancellationToken.None)

                use connection =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, writer.Cancellation)

                let token = connection.Token

                let send = NotificationLine.encode >> writer.Send

                let problem code id text =
                    send (
                        Notification.Problem
                            { id = id
                              session = None
                              code = code
                              text = text }
                    )

                let unavailable request =
                    problem
                        ProblemCode.Unavailable
                        (Some(Request.id request))
                        "The host stopped before answering the request."

                let respond request =
                    task {
                        try
                            let! response = handlers.request request token

                            match response with
                            | Notification.Subscribed(_, target) ->
                                lock publicationGate (fun () ->
                                    let _, channel = clients[writer]
                                    clients[writer] <- target, channel
                                    send response)
                            | Notification.Channel(_, ChannelReply.Subscribed target) ->
                                lock publicationGate (fun () ->
                                    let session, _ = clients[writer]

                                    clients[writer] <-
                                        session, (target |> Option.map (fun snapshot -> snapshot.channel_id))

                                    send response)
                            | Notification.Quitting _ ->
                                publish response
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

                let dispatch () =
                    task {
                        let mutable pending = true

                        while pending do
                            let! available = requests.Reader.WaitToReadAsync()
                            pending <- available

                            let mutable request = Unchecked.defaultof<Request>

                            while requests.Reader.TryRead(&request) do
                                if token.IsCancellationRequested then
                                    unavailable request
                                else
                                    do! respond request
                    }

                let receive () =
                    task {
                        let reader =
                            BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes, drainOversizedLine = false)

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
                                    | Error detail -> send (Notification.Problem detail)
                                    | Ok(Request.QuitAgent _ as request) -> do! respond request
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
                        lock publicationGate (fun () ->
                            handlers.snapshots () |> List.iter send
                            clients.Add(writer, (None, None)))

                        let processing = dispatch ()
                        do! receive ()
                        requests.Writer.TryComplete() |> ignore
                        do! processing
                        do! writer.Complete()
                    with
                    | :? SqliteException as failure -> fail handlers failure
                    // boundary: A snapshot or output failure ends this client's stream.
                    | _ -> writer.Disconnect()
                finally
                    lock publicationGate (fun () -> clients.Remove writer |> ignore)
            }

        let accept handlers cancellation =
            task {
                use linked =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                let token = linked.Token
                let active = ResizeArray<Task>()

                let! failure =
                    task {
                        try
                            while not token.IsCancellationRequested do
                                let! socket = listener.AcceptAsync token
                                active.RemoveAll(fun client -> client.IsCompletedSuccessfully) |> ignore

                                if
                                    active.Count >= maximumClients
                                    || token.IsCancellationRequested
                                    || (socket.Poll(0, SelectMode.SelectRead) && socket.Available = 0)
                                then
                                    socket.Dispose()
                                else
                                    let serveClient () =
                                        task {
                                            use client = socket

                                            try
                                                do! serve handlers client token
                                            with
                                            | :? SocketException
                                            | :? IOException
                                            | :? ObjectDisposedException -> ()
                                        }

                                    active.Add(Task.Run(Func<Task>(fun () -> serveClient ())))

                            return None
                        with
                        | :? OperationCanceledException when token.IsCancellationRequested -> return None
                        // boundary: Join client connections before propagating a listener failure.
                        | failure -> return Some failure
                    }

                linked.Cancel()
                do! Task.WhenAll active

                if fatal.Task.IsCompletedSuccessfully then
                    raise fatal.Task.Result

                failure |> Option.iter raise
            }

        let run handlers (cancellation: CancellationToken) =
            task {
                try
                    cancellation.ThrowIfCancellationRequested()
                    shutdown.Token.ThrowIfCancellationRequested()

                    match BackendDiscovery.prepareSocket directory with
                    | Error detail -> return Error detail
                    | Ok path ->
                        listener.Bind(UnixDomainSocketEndPoint path)

                        try
                            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                            listener.Listen maximumClients
                            ready ()
                            do! accept handlers cancellation
                            return Ok()
                        finally
                            listener.Dispose()
                            File.Delete path
                finally
                    listener.Dispose()
                    finished.TrySetResult() |> ignore
            }

        let complete () =
            lock lifecycle (fun () ->
                if not disposed then
                    shutdown.Cancel()

                if started then finished.Task else Task.FromResult())

        interface ClientTransport with
            member _.Instance = instance
            member _.Mode = HostMode.Shared
            member _.Clients = lock publicationGate (fun () -> clients.Count)
            member _.PublicationGate = publicationGate

            member _.Publish notification = publish notification

            member _.Run(handlers, cancellation) =
                lock lifecycle (fun () ->
                    ObjectDisposedException.ThrowIf(disposed, listener)

                    if started then
                        invalidOp "The host socket transport has already started."

                    started <- true
                    run handlers cancellation)

            member _.Complete() = complete ()

        interface IDisposable with
            member _.Dispose() =
                complete().GetAwaiter().GetResult()

                lock lifecycle (fun () ->
                    if not disposed then
                        disposed <- true
                        listener.Dispose()
                        shutdown.Dispose())

    let create directory maximumClients ready =
        new SocketTransport(directory, maximumClients, ready) :> ClientTransport
