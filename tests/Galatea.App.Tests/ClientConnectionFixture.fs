namespace Galatea.App

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

/// Scripted client transport for interaction tests. Each connection owns its queues.
type ClientConnectionFixture
    (?reconnect: CancellationToken -> Task<Result<IClientConnection, string>>, ?exposeSubscriptions: bool) =
    let requests = Channel.CreateUnbounded<Request>()
    let notifications = Channel.CreateUnbounded<Notification>()

    let disconnect () =
        requests.Writer.TryComplete() |> ignore
        notifications.Writer.TryComplete() |> ignore

    member _.PendingRequests = requests.Reader.Count

    member _.ReadRequest(cancellation: CancellationToken) =
        requests.Reader.ReadAsync(cancellation).AsTask()

    member _.Notify(notification, cancellation: CancellationToken) =
        notifications.Writer.WriteAsync(notification, cancellation).AsTask()

    member _.Disconnect() = disconnect ()
    member this.Connection = this :> IClientConnection

    interface IClientConnection with
        member _.Read cancellation =
            task {
                let! available = notifications.Reader.WaitToReadAsync cancellation

                if available then
                    let! notification = notifications.Reader.ReadAsync cancellation
                    return Some(Ok notification)
                else
                    return None
            }

        member _.Send(request, cancellation) =
            task {
                try
                    match request with
                    | Request.Subscribe(id, session) when not (defaultArg exposeSubscriptions false) ->
                        do! notifications.Writer.WriteAsync(Notification.Subscribed(id, session), cancellation)
                    | _ -> do! requests.Writer.WriteAsync(request, cancellation)

                    return Ok()
                with :? ChannelClosedException ->
                    return
                        Error
                            {
                                id = Some(Request.id request)
                                session = None
                                code = ProblemCode.Refused
                                text = "Connection closed."
                            }
            }

        member _.Reconnect cancellation =
            match reconnect with
            | Some connect -> connect cancellation
            | None -> Task.FromResult(Error "No reconnect was scripted.")

        member _.Close() =
            disconnect ()
            Task.CompletedTask

    interface IDisposable with
        member _.Dispose() = disconnect ()
