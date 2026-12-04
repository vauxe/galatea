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

    type TestTransport =
        inherit ClientTransport
        abstract WaitForCompletion: (string list -> CancellationToken -> Task<Result<unit, string>>) with set

    type private StandaloneTransport
        (runClient:
            IClientConnection
                -> (CancellationToken -> Task<Result<unit, string>>)
                -> CancellationToken
                -> Task<Result<unit, string>>) =
        let gate = obj ()
        let instance = Guid.NewGuid().ToString("N")
        let notifications = Channel.CreateUnbounded<ServerFrame>()
        let stop = new CancellationTokenSource()
        let sends = new SemaphoreSlim(1, 1)
        let sideQuestions = SideQuestionRequests()
        let mutable handlers: ClientHandlers option = None
        let mutable waitForCompletion = fun _ _ -> Task.FromResult(Ok())
        let admitted = HashSet<string>()
        let mutable queued = 0
        let mutable closed = false
        let mutable subscribed: string option = None

        let closeNotifications () =
            lock gate (fun () ->
                closed <- true
                notifications.Writer.TryComplete() |> ignore)

        let complete () =
            closeNotifications ()
            stop.Cancel()
            sideQuestions.Complete()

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

        let groupSubscription =
            ChannelSubscription(
                publish,
                (fun frame -> (NotificationLine.encode frame).sourceBytes),
                fun () ->
                    closeNotifications ()
                    stop.Cancel()
            )

        let respond (current: ClientHandlers) request cancellation =
            task {
                match request with
                | Request.Group(_, GroupRequest.Subscribe target) ->
                    lock gate (fun () -> groupSubscription.Start target)
                | _ -> ()

                let! result = current.request request cancellation

                lock gate (fun () ->
                    match request, result with
                    | Request.Group(_, GroupRequest.Subscribe _), _ -> groupSubscription.Complete(result, result)
                    | _, ServerFrame.Reply(HostReply.Accepted(_, _, session, _, _)) ->
                        admitted.Add session |> ignore
                        publish result
                    | _, ServerFrame.Reply(HostReply.Subscribed(_, target)) ->
                        subscribed <- target
                        publish result

                        target
                        |> Option.bind current.sessionDetail
                        |> Option.iter (HostEvent.Session >> ServerFrame.Event >> publish)
                    | _ -> publish result)

                match result with
                | ServerFrame.Reply(HostReply.Quitting _) ->
                    publish (ServerFrame.Event HostEvent.Stopping)
                    current.stop ()
                | _ -> ()
            }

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
                                |> Option.map (fun failure -> Error(ClientReadError.Connection failure.Message))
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

                            match request with
                            | Request.Btw _
                            | Request.Settings(_, SettingsRequest.AvailableModels _) ->
                                let run () =
                                    task {
                                        try
                                            do! respond current request stop.Token
                                        with
                                        | :? OperationCanceledException when stop.IsCancellationRequested -> ()
                                        // boundary: An escaping side-question handler fault stops the host.
                                        | failure -> current.failed failure
                                    }

                                if not (sideQuestions.TryStart run) then
                                    publish (SideQuestionRequests.Busy request)

                                return Ok()
                            | _ ->
                                try
                                    do! respond current request linked.Token
                                    return Ok()
                                with
                                | :? OperationCanceledException as failure when linked.IsCancellationRequested ->
                                    return raise failure
                                // boundary: ClientHandlers.respond already answered handler faults; what escapes stops the host.
                                | failure ->
                                    current.failed failure
                                    return raise failure
                        finally
                            if not urgent then
                                sends.Release() |> ignore
                    }

                member _.Reconnect _ =
                    Task.FromResult(Error "A standalone host has no separate connection to reopen.")

                member _.Close() = complete ()
            }

        interface TestTransport with
            member _.WaitForCompletion
                with set value = waitForCompletion <- value

        interface ClientTransport with
            member _.Instance = instance
            member _.Mode = HostMode.Standalone
            member _.Clients = 1
            member _.ReadPublication read = lock gate read

            member this.PublishPrepared prepare =
                lock gate (fun () -> prepare () |> List.iter (this :> ClientTransport).Publish)

            member _.Publish notification =
                let session = NotificationRouting.detailSession notification
                let group = NotificationRouting.detailChannel notification

                lock gate (fun () ->
                    if session.IsNone || subscribed = session then
                        if group.IsSome && groupSubscription.Target = group then
                            groupSubscription.Publish(notification, notification)
                        elif group.IsNone || NotificationRouting.isGroupDeletion notification then
                            publish notification)

            member _.Run(current, cancellation) =
                task {
                    use _hostStop = cancellation.Register(fun () -> stop.Cancel())

                    lock gate (fun () ->
                        handlers <- Some current
                        current.snapshots () |> List.iter publish)

                    let finishInput token =
                        task {
                            let sessions = lock gate (fun () -> List.ofSeq admitted)
                            let! result = waitForCompletion sessions token
                            do! sideQuestions.Complete().WaitAsync(token)
                            closeNotifications ()
                            return result
                        }

                    try
                        try
                            return! runClient connection finishInput stop.Token
                        with :? OperationCanceledException when stop.IsCancellationRequested ->
                            return raise (OperationCanceledException(cancellation))
                    finally
                        stop.Cancel()
                }

            member _.Complete() = task { do! complete () }

        interface IDisposable with
            member _.Dispose() =
                complete().GetAwaiter().GetResult()
                stop.Dispose()
                sends.Dispose()

    let create runClient =
        new StandaloneTransport(runClient) :> TestTransport
