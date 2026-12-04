namespace Galatea.App

open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.App.Backend
open Galatea.App.Transport

[<AutoOpen>]
module internal RequestFixtures =
    let private wireBody request =
        use json = JsonDocument.Parse(ClientProtocol.encode request)
        json.RootElement.GetProperty("args").Clone()

    let (|ControlRequest|_|) =
        function
        | Request.Control(id, _) as request -> Some(id, wireBody request)
        | _ -> None

    let (|SettingsRequest|_|) =
        function
        | Request.Settings(id, _) as request -> Some(id, wireBody request)
        | _ -> None

    let (|HistoryRequest|_|) =
        function
        | Request.ReadHistory(id, _) as request -> Some(id, wireBody request)
        | _ -> None

module internal BackendFixture =
    let private relay
        (requests: Request list)
        (notifications: ResizeArray<string>)
        (connection: IClientConnection)
        (finish: CancellationToken -> Task<Result<unit, string>>)
        (token: CancellationToken)
        =
        task {
            use stop = CancellationTokenSource.CreateLinkedTokenSource token

            let receiving =
                task {
                    let mutable reading = true
                    let mutable result = Ok()

                    try
                        while reading do
                            match! connection.Read stop.Token with
                            | Some(Ok notification) -> notifications.Add(Protocol.encode notification)
                            | Some(Error reason) ->
                                result <- Error reason.text
                                reading <- false
                            | None -> reading <- false
                    with :? System.OperationCanceledException when stop.IsCancellationRequested ->
                        ()

                    return result
                }

            return!
                Galatea.TestSupport.withAsyncCleanup
                    (fun () ->
                        task {
                            for request in requests do
                                match! connection.Send(request, stop.Token) with
                                | Ok() -> ()
                                | Error problem -> failtest problem.text

                            match! finish stop.Token with
                            | Ok() -> return! receiving
                            | Error reason -> return Error reason
                        })
                    (fun () ->
                        task {
                            do! stop.CancelAsync()
                            let! _ = receiving
                            return ()
                        })
        }

    let run directory lines cancellation =
        task {
            let requests =
                lines
                |> List.map (
                    Protocol.decode ClientLimits.maxObjectUtf8Bytes
                    >> Result.defaultWith (fun problem -> failtest problem.text)
                )

            let notifications = ResizeArray<string>()

            let! result =
                TestAgentBackend.standalone
                    Fixtures.services
                    directory
                    (fun _ -> InProcessTransport.create (relay requests notifications))
                    cancellation

            return result |> Result.map (fun () -> List.ofSeq notifications)
        }
