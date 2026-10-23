namespace Galatea.App

open System
open System.IO
open System.Threading
open Galatea.Protocol
open System.Text.Json

[<AutoOpen>]
module internal RequestFixtures =
    let private wireBody request =
        use json = JsonDocument.Parse(ClientProtocol.encode request)
        json.RootElement.Clone()

    let (|ControlRequest|_|) =
        function
        | Request.Control(id, request) -> Some(id, ControlRequest.toJson id request)
        | _ -> None

    let (|WorkspaceRequest|_|) =
        function
        | Request.Execute(id, RequestOperation.Workspace _, _) as request -> Some(id, wireBody request)
        | _ -> None

    let (|SettingsRequest|_|) =
        function
        | Request.Execute(id, RequestOperation.Settings _, _) as request -> Some(id, wireBody request)
        | _ -> None

    let (|RecallRequest|_|) =
        function
        | Request.Execute(id, RequestOperation.Recall, _)
        | Request.ReadHistory(id, _) as request -> Some(id, wireBody request)
        | _ -> None

module internal BackendFixture =
    let stdio (input: Stream) (output: TextWriter) cancellation =
        let gate = obj ()
        let instance = Guid.NewGuid().ToString("N")

        let writer =
            new ClientOutput(output, ClientTransports.outputBytes, (fun () -> input.Close()), cancellation)

        { new ClientTransport with
            member _.Instance = instance
            member _.PublicationGate = gate

            member _.Publish notification =
                lock gate (fun () -> writer.Send(NotificationLine.encode notification))

            member _.Run(handlers, _, cancellation) =
                task {
                    use reading =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, writer.Cancellation)
                    // stdin implementations need not honor ReadAsync cancellation.
                    // Stop only the input here; Complete still drains final output.
                    use _closeInput = reading.Token.Register(fun () -> input.Close())

                    try
                        lock gate (fun () ->
                            handlers.snapshots () |> List.iter (NotificationLine.encode >> writer.Send))

                        let reader = LineReader(input, ClientLimits.maxObjectUtf8Bytes)
                        let mutable active = true

                        while active do
                            let! line = reader.Read reading.Token

                            match line with
                            | None -> active <- false
                            | Some result ->
                                let decoded =
                                    result
                                    |> Result.mapError (fun text ->
                                        { id = None
                                          session = None
                                          text = text })
                                    |> Result.bind (Protocol.decode ClientLimits.maxObjectUtf8Bytes)

                                match decoded with
                                | Ok request ->
                                    writer.Send(
                                        NotificationLine.encode (handlers.request request CancellationToken.None)
                                    )
                                | Error error -> writer.Send(NotificationLine.encode (Notification.Problem error))
                    with
                    | :? OperationCanceledException
                    | :? ObjectDisposedException
                    | :? IOException when cancellation.IsCancellationRequested ->
                        cancellation.ThrowIfCancellationRequested()
                }

            member _.Complete() = writer.Complete()
            member _.Dispose() = (writer :> IDisposable).Dispose() }

    let run directory input output cancellation =
        task {
            let! result =
                AgentHost.withTransport directory false (fun _ -> stdio input output cancellation) cancellation

            return
                result
                |> Result.bind (fun started ->
                    if started then
                        Ok()
                    else
                        Error "Another backend owns this store.")
        }
