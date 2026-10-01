namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.WebSockets
open System.Text
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core

module internal CodexTransport =
    let read configuration session (authorization: ProviderHttp.RequestAuthorization) body onData cancellation =
        task {
            use socket = new ClientWebSocket()
            socket.Options.CollectHttpResponseDetails <- true

            for name, value in authorization.headers do
                socket.Options.SetRequestHeader(name, value)

            socket.Options.SetRequestHeader("OpenAI-Beta", "responses_websockets=2026-02-06")
            let builder = UriBuilder(configuration.baseUrl.TrimEnd('/') + "/responses")
            builder.Scheme <- if builder.Scheme = "https" then "wss" else "ws"
            let mutable unsupported = false

            try
                do! socket.ConnectAsync(builder.Uri, ProviderHttp.http, cancellation)
            with :? WebSocketException as failure ->
                if socket.HttpStatusCode = HttpStatusCode.UpgradeRequired then
                    unsupported <- true
                elif int socket.HttpStatusCode >= 300 then
                    use response = new HttpResponseMessage(socket.HttpStatusCode)

                    for headers in socket.HttpResponseHeaders |> Option.ofObj |> Option.toList do
                        for header in headers do
                            response.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore

                    return raise (ProviderHttp.statusFailure response "")
                else
                    return raise failure

            if unsupported then
                do!
                    ProviderHttp.readSse
                        configuration.maxResponseBytes
                        (configuration.baseUrl.TrimEnd('/') + "/responses")
                        authorization
                        body
                        true
                        onData
                        cancellation
            else
                let request = JsonNode.Parse(body: string) |> nonNull
                request.AsObject().Remove("stream") |> ignore
                request["type"] <- ProviderJson.text "response.create"
                let metadata = JsonObject()
                let sessionId = SessionId.toText session
                metadata["session_id"] <- ProviderJson.text sessionId
                metadata["thread_id"] <- ProviderJson.text sessionId

                if configuration.kind = ProviderKind.ChatGptLite then
                    metadata["ws_request_header_x_openai_internal_codex_responses_lite"] <- ProviderJson.text "true"

                request["client_metadata"] <- metadata
                let bytes = Utf8.encode (request.ToJsonString())
                do! socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellation)
                let buffer = Array.zeroCreate<byte> 8192
                use message = new MemoryStream()
                let mutable total = 0
                let mutable reading = true
                let utf8 = UTF8Encoding(false, true)

                while reading do
                    let! frame = socket.ReceiveAsync(buffer.AsMemory(), cancellation)

                    if frame.MessageType = WebSocketMessageType.Close then
                        raise (IOException "Codex socket closed before the response finished.")

                    if frame.MessageType <> WebSocketMessageType.Text then
                        raise (ProviderJson.InvalidResponse "Unexpected binary provider frame.")

                    if frame.Count > configuration.maxResponseBytes - total then
                        raise (InvalidDataException "Codex response exceeds its byte limit.")

                    total <- total + frame.Count
                    message.Write(buffer, 0, frame.Count)

                    if frame.EndOfMessage then
                        let payload = utf8.GetString(message.GetBuffer(), 0, int message.Length)
                        message.SetLength 0L
                        reading <- onData payload

                socket.Abort()
        }
