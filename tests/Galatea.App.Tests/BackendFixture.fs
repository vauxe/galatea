namespace Galatea.App

open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.App.Backend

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
    let run directory lines cancellation =
        TestAgentBackend.withClient
            Fixtures.services
            directory
            (fun connection token ->
                task {
                    let replies = ResizeArray<ServerFrame>()

                    for line in lines do
                        let request =
                            Protocol.decode ClientLimits.maxObjectUtf8Bytes line
                            |> Result.defaultWith (fun problem -> failtest problem.text)

                        match! CliRequest.exchangeTracked connection token token ignore request with
                        | Ok reply -> replies.Add reply
                        | Error(CliRequest.ExchangeError.HostProblem problem) ->
                            replies.Add(ServerFrame.Problem problem)
                        | Error failure -> failtest failure.text

                    return Ok(replies |> Seq.map Protocol.encode |> List.ofSeq)
                })
            cancellation
