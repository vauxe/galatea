namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

/// Scripted client transport for interaction tests. Each connection owns its queues.
type ClientConnectionFixture(?reconnect: CancellationToken -> Task<IClientConnection>) =
    let requests = Channel.CreateUnbounded<Request>()
    let notifications = Channel.CreateUnbounded<Notification>()

    let disconnect () =
        requests.Writer.TryComplete() |> ignore
        notifications.Writer.TryComplete() |> ignore

    member _.PendingRequests = requests.Reader.Count

    member _.ReadRequest(cancellation: CancellationToken) =
        requests.Reader.ReadAsync(cancellation).AsTask()

    member _.Notify(notification, cancellation: CancellationToken) =
        let captured =
            match notification with
            | Notification.Query(kind, id, body) -> Notification.Query(kind, id, body.Clone())
            | value -> value

        notifications.Writer.WriteAsync(captured, cancellation).AsTask()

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
                    do! requests.Writer.WriteAsync(request, cancellation)
                    return Ok()
                with :? ChannelClosedException ->
                    return
                        Error
                            { id = Some(Request.id request)
                              session = None
                              text = "Connection closed." }
            }

        member _.Reconnect cancellation =
            match reconnect with
            | Some connect -> connect cancellation
            | None -> Task.FromException<IClientConnection>(IOException "No reconnect was scripted.")

        member _.Close() =
            disconnect ()
            Task.CompletedTask

    interface IDisposable with
        member _.Dispose() = disconnect ()
