namespace Galatea.App.Transport

open System
open System.IO
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.Protocol

type private AttachmentFailure =
    | ListenerAbsent of string
    | GreetingInterrupted of detail: string
    | AttachmentRejected of string

    member this.Detail =
        match this with
        | ListenerAbsent detail
        | GreetingInterrupted detail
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

            return
                packet
                |> Option.map (
                    Result.mapError ClientReadError.Connection
                    >> Result.bind (ClientProtocol.readFrame maximumBytes)
                )
        }

    let lifetime = new CancellationTokenSource()
    let token = lifetime.Token
    let writeGate = AsyncResourceGate(token)

    let incoming =
        Channel.CreateBounded<Result<ServerFrame, ClientReadError>>(BoundedChannelOptions(8, SingleWriter = true))

    do incoming.Writer.TryWrite(Ok greeting) |> ignore

    let disconnect =
        lazy
            (let pending =
                task {
                    try
                        do! lifetime.CancelAsync()
                    finally
                        stream.Dispose()
                }
                :> Task

             // The reader can disconnect before the owner calls Close.
             pending.ContinueWith(
                 (fun (failed: Task) -> failed.Exception |> ignore),
                 CancellationToken.None,
                 TaskContinuationOptions.OnlyOnFaulted
                 ||| TaskContinuationOptions.ExecuteSynchronously,
                 TaskScheduler.Default
             )
             |> ignore

             pending)

    let receive =
        task {
            try
                try
                    let mutable reading = true

                    while reading do
                        match! readNotification reader token with
                        | None -> reading <- false
                        | Some(Error(ClientReadError.Connection detail)) -> raise (InvalidDataException detail)
                        | Some packet -> do! incoming.Writer.WriteAsync(packet, token)

                    incoming.Writer.TryComplete() |> ignore
                with
                | :? OperationCanceledException when token.IsCancellationRequested ->
                    incoming.Writer.TryComplete() |> ignore
                // boundary: The connection reader reports a stream or decode failure through the incoming channel.
                | error -> incoming.Writer.TryComplete error |> ignore
            finally
                // The connection owner joins the shared disconnect operation.
                disconnect.Value |> ignore
        }

    let close =
        lazy
            (task {
                try
                    do! Task.WhenAll(disconnect.Value, writeGate.Close(), receive)
                finally
                    lifetime.Dispose()
            }
            :> Task)

    interface IClientConnection with
        member _.Read cancellation =
            task {
                try
                    let! notification = incoming.Reader.ReadAsync cancellation
                    return Some notification
                with :? ChannelClosedException as error ->
                    return
                        error.InnerException
                        |> Option.ofObj
                        |> Option.map (fun failure -> Error(ClientReadError.Connection failure.Message))
            }

        member _.Send(request, cancellation) =
            task {
                let refuse code text =
                    Error
                        {
                            owner = ProblemOwner.Request(Request.id request)
                            code = code
                            text = text
                        }

                let encoded =
                    try
                        let text = ClientProtocol.encode request

                        if Encoding.UTF8.GetByteCount text > maximumBytes then
                            refuse ProblemCode.TooLarge "Request exceeds its byte limit."
                        else
                            Ok text
                    with :? ArgumentException as error ->
                        refuse ProblemCode.InvalidRequest error.Message

                match encoded with
                | Error problem -> return Error problem
                | Ok encoded ->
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
                                        disconnect.Value |> ignore
                                        ExceptionDispatchInfo.Throw error
                                        return raise error
                                }
                        )
            }

        member _.Reconnect cancellation =
            SocketClientConnection.Connect(directory, cancellation)

        member _.Close() = close.Value

    static member private TryAttach(directory, path, cancellation: CancellationToken) =
        task {
            match BackendDiscovery.verifySocket directory path with
            | Error detail -> return Error(AttachmentRejected detail)
            | Ok None -> return Error(ListenerAbsent "The host socket does not exist.")
            | Ok(Some _) ->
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
                            | Some(Ok(ServerFrame.Event(HostEvent.Host _) as greeting)) ->
                                let connection = new SocketClientConnection(directory, stream, reader, greeting)
                                attached <- true
                                return Ok(connection :> IClientConnection)
                            | None -> return Error(GreetingInterrupted "The shared host closed before its greeting.")
                            | Some(Ok(ServerFrame.Problem problem)) -> return Error(AttachmentRejected problem.text)
                            | Some(Error detail) -> return Error(AttachmentRejected detail.text)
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
                    return Error(GreetingInterrupted("The shared host closed before its greeting. " + failure.Message))
                | :? SocketException as failure ->
                    return Error(AttachmentRejected("Cannot connect to the shared host. " + failure.Message))
                | :? IOException as failure when
                    (match failure.InnerException with
                     | :? SocketException as socket -> socket.SocketErrorCode = SocketError.ConnectionReset
                     | _ -> false)
                    ->
                    return Error(GreetingInterrupted("The shared host closed before its greeting. " + failure.Message))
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
            let! outcome = SocketClientConnection.TryAttach(directory, path, cancellation)
            return outcome |> Result.mapError _.Detail
        }

    static member private Discover(directory, path, cancellation) =
        let rec attempt remaining =
            task {
                match! SocketClientConnection.TryAttach(directory, path, cancellation) with
                | Error(GreetingInterrupted _) when remaining > 0 ->
                    do! Task.Delay(100, cancellation)
                    return! attempt (remaining - 1)
                | result -> return result
            }

        attempt 5

    static member Connect(directory, cancellation) =
        task {
            match BackendDiscovery.socketPath directory with
            | Error detail -> return Error detail
            | Ok path ->
                let discover token =
                    task {
                        match! SocketClientConnection.Discover(directory, path, token) with
                        | Ok connection -> return Ok(Some connection)
                        | Error(ListenerAbsent _) -> return Ok None
                        | Error failure -> return Error failure.Detail
                    }

                return! Supervisor.connect directory discover cancellation
        }

    static member AttachRunning(directory, cancellation) =
        task {
            match BackendDiscovery.socketPath directory with
            | Error detail -> return Error detail
            | Ok path ->
                match! SocketClientConnection.Discover(directory, path, cancellation) with
                | Ok connection -> return Ok connection
                | Error(ListenerAbsent _) -> return Error "No background host is running."
                | Error failure -> return Error failure.Detail
        }
