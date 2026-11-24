namespace Galatea.App.Transport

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
    /// Observations the owning client may leave unread before the host treats it as stalled.
    /// Notifications stay typed in process, so the bound counts them instead of encoding each one.
    let maximumQueued = 4096

    type private StandaloneTransport
        (runClient:
            IClientConnection
                -> (CancellationToken -> Task<Result<unit, string>>)
                -> CancellationToken
                -> Task<Result<unit, string>>) =
        let gate = obj ()
        let instance = Guid.NewGuid().ToString("N")
        let notifications = Channel.CreateUnbounded<Notification>()
        let stop = new CancellationTokenSource()
        let sends = new SemaphoreSlim(1, 1)
        let mutable handlers: ClientHandlers option = None
        let admitted = HashSet<string>()
        let mutable queued = 0
        let mutable closed = false
        let mutable subscribed: string option = None
        let mutable channelSubscription: string option = None

        let complete () =
            lock gate (fun () ->
                closed <- true
                notifications.Writer.TryComplete() |> ignore)

        let publish notification =
            lock gate (fun () ->
                if not closed then
                    if queued >= maximumQueued then
                        closed <- true

                        let failure =
                            IOException "The standalone client's observation queue exceeded its limit."

                        notifications.Writer.TryComplete failure |> ignore
                        handlers |> Option.iter (fun current -> current.failed failure)
                    else
                        queued <- queued + 1
                        notifications.Writer.TryWrite notification |> ignore)

        let connection =
            { new IClientConnection with
                member _.Read cancellation =
                    task {
                        try
                            let! notification = notifications.Reader.ReadAsync(cancellation)
                            lock gate (fun () -> queued <- queued - 1)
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
                            let current =
                                lock gate (fun () ->
                                    if closed then
                                        raise (IOException "The standalone client has closed.")

                                    handlers
                                    |> Option.defaultWith (fun () -> invalidOp "The application is not ready."))

                            try
                                let! result = current.request request linked.Token

                                lock gate (fun () ->
                                    match result with
                                    | Notification.Accepted(_, session, _, _) -> admitted.Add session |> ignore
                                    | Notification.Subscribed(_, target) -> subscribed <- target
                                    | Notification.Channel(_, ChannelReply.Subscribed target) ->
                                        channelSubscription <-
                                            target |> Option.map (fun snapshot -> snapshot.channel_id)
                                    | _ -> ()

                                    publish result)

                                match result with
                                | Notification.Quitting _ -> current.stop ()
                                | _ -> ()

                                return Ok()
                            with
                            | :? OperationCanceledException as failure when linked.IsCancellationRequested ->
                                return raise failure
                            // ClientHandlers.respond already answered handler faults; what escapes stops the host.
                            | failure ->
                                current.failed failure

                                return raise failure
                        finally
                            if not urgent then
                                sends.Release() |> ignore
                    }

                member _.Reconnect _ =
                    Task.FromResult(Error "A standalone host has no separate connection to reopen.")

                member _.Close() =
                    complete ()
                    Task.CompletedTask }

        interface ClientTransport with
            member _.Instance = instance
            member _.Mode = HostMode.Standalone
            member _.Clients = 1
            member _.PublicationGate = gate

            member _.Publish notification =
                let session = NotificationRouting.detailSession notification
                let channel = NotificationRouting.detailChannel notification

                lock gate (fun () ->
                    if
                        (session.IsNone || subscribed = session)
                        && (channel.IsNone || channelSubscription = channel)
                    then
                        publish notification)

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
                        return! runClient connection finishInput linked.Token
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
