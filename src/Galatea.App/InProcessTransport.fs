namespace Galatea.App

open System
open System.IO
open System.Collections.Generic
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

/// Direct operations and bounded observations for the client that owns this host.
module internal InProcessTransport =
    type private StandaloneTransport
        (runClient:
            IClientConnection -> (CancellationToken -> Task<Result<unit, string>>) -> CancellationToken -> Task<unit>) =
        let gate = obj ()
        let instance = Guid.NewGuid().ToString("N")
        let notifications = Channel.CreateUnbounded<Notification * int64>()
        let stop = new CancellationTokenSource()
        let sends = new SemaphoreSlim(1, 1)
        let mutable handlers: ClientHandlers option = None
        let admitted = HashSet<string>()
        let mutable queuedBytes = 0L
        let mutable closed = false

        let complete () =
            lock gate (fun () ->
                closed <- true
                notifications.Writer.TryComplete() |> ignore)

        let publish notification =
            let bytes = int64 (Encoding.UTF8.GetByteCount(Protocol.encode notification))

            lock gate (fun () ->
                if not closed then
                    if
                        bytes > int64 ClientLimits.maxObjectUtf8Bytes
                        || bytes > ClientTransports.outputBytes - queuedBytes
                    then
                        closed <- true

                        let failure =
                            IOException "The standalone client's observation queue exceeded its limit."

                        notifications.Writer.TryComplete failure |> ignore
                        handlers |> Option.iter (fun current -> current.failed failure)
                    else
                        queuedBytes <- queuedBytes + bytes
                        notifications.Writer.TryWrite(notification, bytes) |> ignore)

        let connection =
            { new IClientConnection with
                member _.Read cancellation =
                    task {
                        try
                            let! notification, bytes = notifications.Reader.ReadAsync(cancellation)
                            lock gate (fun () -> queuedBytes <- queuedBytes - bytes)
                            return Some(Ok notification)
                        with :? ChannelClosedException as error ->
                            return
                                error.InnerException
                                |> Option.ofObj
                                |> Option.map (fun failure -> Error failure.Message)
                    }

                member _.Send(request, cancellation) =
                    task {
                        use linked =
                            CancellationTokenSource.CreateLinkedTokenSource(cancellation, stop.Token)

                        let urgent =
                            match request with
                            | Request.QuitAgent _ -> true
                            | _ -> false

                        if not urgent then
                            do! sends.WaitAsync linked.Token

                        try
                            if
                                Encoding.UTF8.GetByteCount(ClientProtocol.encode request) > ClientLimits.maxObjectUtf8Bytes
                            then
                                return
                                    Error
                                        { id = Some(Request.id request)
                                          session = None
                                          text = "Request exceeds its byte limit." }
                            else
                                let current =
                                    lock gate (fun () ->
                                        if closed then
                                            raise (IOException "The standalone client has closed.")

                                        handlers
                                        |> Option.defaultWith (fun () -> invalidOp "The application is not ready."))

                                try
                                    let! result =
                                        Task.Run<Notification>(
                                            (fun () -> current.request request linked.Token),
                                            linked.Token
                                        )

                                    match result with
                                    | Notification.Accepted(_, session, _, _) ->
                                        lock gate (fun () -> admitted.Add session |> ignore)
                                    | _ -> ()

                                    publish result
                                    return Ok()
                                with
                                | :? OperationCanceledException as failure when linked.IsCancellationRequested ->
                                    return raise failure
                                | failure ->
                                    current.failed failure

                                    return raise failure
                        finally
                            if not urgent then
                                sends.Release() |> ignore
                    }

                member _.Reconnect _ =
                    Task.FromException<IClientConnection>(
                        IOException "A standalone host has no separate connection to reopen."
                    )

                member _.Close() =
                    complete ()
                    Task.CompletedTask }

        interface ClientTransport with
            member _.Instance = instance
            member _.Mode = HostMode.Standalone
            member _.PublicationGate = gate
            member _.Publish notification = publish notification

            member _.Run(current, cancellation) =
                task {
                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, stop.Token)

                    lock gate (fun () ->
                        handlers <- Some current
                        current.snapshots () |> List.iter publish)

                    let finishInput token =
                        task {
                            let sessions = lock gate (fun () -> List.ofSeq admitted)
                            let! result = current.waitForCompletion sessions token
                            complete ()
                            return result
                        }

                    try
                        do! runClient connection finishInput linked.Token
                    with :? OperationCanceledException when linked.IsCancellationRequested ->
                        return raise (OperationCanceledException(cancellation))
                }

            member _.Complete() =
                complete ()
                Task.FromResult()

        interface IDisposable with
            member _.Dispose() =
                complete ()
                stop.Cancel()
                stop.Dispose()
                sends.Dispose()

    let create runClient =
        new StandaloneTransport(runClient) :> ClientTransport
