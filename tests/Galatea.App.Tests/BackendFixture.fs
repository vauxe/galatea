namespace Galatea.App

open System
open System.IO
open System.Threading
open Galatea.Protocol
open System.Text.Json
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Transport

[<AutoOpen>]
module internal RequestFixtures =
    let private wireBody request =
        use json = JsonDocument.Parse(ClientProtocol.encode request)
        json.RootElement.Clone()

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
    let run directory input output cancellation =
        AgentBackend.standalone
            Composition.services
            directory
            (fun _ ->
                InProcessTransport.create (fun connection finish token ->
                    ScriptClient.relayAndDrain finish directory connection input output token))
            cancellation
