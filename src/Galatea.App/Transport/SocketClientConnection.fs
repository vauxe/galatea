namespace Galatea.App.Transport

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.Protocol

type private AttachmentFailure =
    | ListenerAbsent of string
    | GreetingInterrupted of endpoint: struct (uint64 * DateTime) * detail: string
    | AttachmentRejected of string

    member this.Detail =
        match this with
        | ListenerAbsent detail
        | GreetingInterrupted(_, detail)
        | AttachmentRejected detail -> detail

type internal SocketClientConnection private (directory, stream: NetworkStream, reader: BoundedLineReader, greeting) =
    static let maximumBytes = ClientLimits.maxObjectUtf8Bytes

    static let readNotification (reader: BoundedLineReader) cancellation =
        task {
            let! initial = reader.Read cancellation
            let mutable packet = initial

            while packet
                  |> Option.exists (function
                      | Ok line -> String.IsNullOrWhiteSpace line
                      | Error _ -> false) do
                let! next = reader.Read cancellation
                packet <- next

            return packet |> Option.map (Result.bind (ClientProtocol.decode maximumBytes))
        }

    let lifetime = new CancellationTokenSource()
    let token = lifetime.Token
    let writeGate = AsyncResourceGate(token)

    let incoming =
        Channel.CreateBounded<Notification>(BoundedChannelOptions(8, SingleWriter = true))

    let connectionGate = obj ()
    let mutable disconnected = false

    do incoming.Writer.TryWrite greeting |> ignore

    let disconnect () =
        lock connectionGate (fun () ->
            if not disconnected then
                disconnected <- true
                lifetime.Cancel()
                stream.Dispose())

    let receive =
        task {
            try
                try
                    let mutable reading = true

                    while reading do
                        match! readNotification reader token with
                        | None -> reading <- false
                        | Some(Ok notification) -> do! incoming.Writer.WriteAsync(notification, token)
                        | Some(Error detail) -> raise (InvalidDataException detail)

                    incoming.Writer.TryComplete() |> ignore
                with
                | :? OperationCanceledException when token.IsCancellationRequested ->
                    incoming.Writer.TryComplete() |> ignore
                // boundary: The connection reader reports a stream or decode failure through the incoming channel.
                | error -> incoming.Writer.TryComplete error |> ignore
            finally
                disconnect ()
        }

    let close =
        lazy
            (task {
                disconnect ()
                do! writeGate.Close()
                do! receive
                lifetime.Dispose()
            }
            :> Task)

    interface IClientConnection with
        member _.Read cancellation =
            task {
                try
                    let! notification = incoming.Reader.ReadAsync cancellation
                    return Some(Ok notification)
                with :? ChannelClosedException as error ->
                    return
                        error.InnerException
                        |> Option.ofObj
                        |> Option.map (fun failure -> Error failure.Message)
            }

        member _.Send(request, cancellation) =
            task {
                let encoded = ClientProtocol.encode request

                if Encoding.UTF8.GetByteCount encoded > maximumBytes then
                    return
                        Error
                            {
                                id = Some(Request.id request)
                                session = None
                                code = ProblemCode.TooLarge
                                text = "Request exceeds its byte limit."
                            }
                else
                    return!
                        writeGate.Run(
                            cancellation,
                            fun stop ->
                                task {
                                    let bytes = Utf8.encode (encoded + "\n")

                                    try
                                        do! stream.WriteAsync(bytes.AsMemory(), stop)
                                        do! stream.FlushAsync(stop)
                                        return Ok()
                                    // boundary: A failed write may have left a partial frame on this connection.
                                    with error ->
                                        disconnect ()
                                        return raise error
                                }
                        )
            }

        member _.Reconnect cancellation =
            SocketClientConnection.Connect(directory, cancellation)

        member _.Close() = close.Value

    static member private TryAttach(directory, path, retired, cancellation: CancellationToken) =
        task {
            match BackendDiscovery.verifySocket directory path with
            | Error detail -> return Error(AttachmentRejected detail)
            | Ok None -> return Error(ListenerAbsent "The host socket does not exist.")
            | Ok(Some endpoint) when retired = Some endpoint ->
                return Error(ListenerAbsent "Waiting for the previous host socket to retire.")
            | Ok(Some endpoint) ->
                use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
                timeout.CancelAfter(TimeSpan.FromSeconds 15.)

                let socket =
                    new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                let mutable attached = false
                let mutable connected = false

                try
                    try
                        do! socket.ConnectAsync(UnixDomainSocketEndPoint path, timeout.Token)
                        connected <- true
                        let stream = new NetworkStream(socket, ownsSocket = true)

                        try
                            let reader = BoundedLineReader(stream, maximumBytes)

                            match! readNotification reader timeout.Token with
                            | Some(Ok(Notification.Host _ as greeting)) ->
                                let connection = new SocketClientConnection(directory, stream, reader, greeting)
                                attached <- true
                                return Ok(connection :> IClientConnection)
                            | None ->
                                return
                                    Error(GreetingInterrupted(endpoint, "The shared host closed before its greeting."))
                            | Some(Ok(Notification.Problem problem)) -> return Error(AttachmentRejected problem.text)
                            | Some _ ->
                                return Error(AttachmentRejected "The shared host did not send a valid host greeting.")
                        finally
                            if not attached then
                                stream.Dispose()
                    finally
                        if not attached then
                            socket.Dispose()
                with
                | :? SocketException as failure when not connected && BackendDiscovery.listenerAbsent failure ->
                    return Error(ListenerAbsent("Cannot connect to the shared host. " + failure.Message))
                | :? SocketException as failure when failure.SocketErrorCode = SocketError.ConnectionReset ->
                    return
                        Error(
                            GreetingInterrupted(
                                endpoint,
                                "The shared host closed before its greeting. " + failure.Message
                            )
                        )
                | :? SocketException as failure ->
                    return Error(AttachmentRejected("Cannot connect to the shared host. " + failure.Message))
                | :? IOException as failure when
                    (match failure.InnerException with
                     | :? SocketException as socket -> socket.SocketErrorCode = SocketError.ConnectionReset
                     | _ -> false)
                    ->
                    return
                        Error(
                            GreetingInterrupted(
                                endpoint,
                                "The shared host closed before its greeting. " + failure.Message
                            )
                        )
                | :? IOException as failure ->
                    return Error(AttachmentRejected("Cannot connect to the shared host. " + failure.Message))
                | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                    return
                        Error(
                            AttachmentRejected
                                "The shared host did not respond within 15 seconds. Check supervisor.log or the terminal running galatea host."
                        )
        }

    static member Attach(directory, path, cancellation) =
        task {
            let! outcome = SocketClientConnection.TryAttach(directory, path, None, cancellation)
            return outcome |> Result.mapError _.Detail
        }

    static member Connect(directory, cancellation) =
        task {
            match BackendDiscovery.socketPath directory with
            | Error detail -> return Error detail
            | Ok path ->
                let mutable retired = None

                let discover token =
                    task {
                        match! SocketClientConnection.TryAttach(directory, path, retired, token) with
                        | Ok connection -> return Ok(Some connection)
                        | Error(AttachmentRejected detail) -> return Error detail
                        | Error(GreetingInterrupted(endpoint, _)) ->
                            retired <- Some endpoint
                            return Ok None
                        | Error(ListenerAbsent _) -> return Ok None
                    }

                return! Supervisor.connect directory discover cancellation
        }

    static member AttachRunning(directory, cancellation) =
        task {
            match BackendDiscovery.socketPath directory with
            | Error detail -> return Error detail
            | Ok path ->
                match! SocketClientConnection.TryAttach(directory, path, None, cancellation) with
                | Ok connection -> return Ok connection
                | Error(ListenerAbsent _ | GreetingInterrupted _) -> return Error "No background host is running."
                | Error(AttachmentRejected detail) -> return Error detail
        }
