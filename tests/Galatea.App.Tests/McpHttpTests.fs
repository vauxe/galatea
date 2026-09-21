module Galatea.App.McpHttpTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto

let tests =
    testList
        "MCP HTTP"
        [ testList
              "integration"
              [ testCase "each POST uses the selected bearer and session binding"
                <| fun () ->
                    use port = new TcpListener(IPAddress.Loopback, 0)
                    port.Start()
                    let number = (port.LocalEndpoint :?> IPEndPoint).Port
                    port.Stop()
                    use listener = new HttpListener()
                    let endpoint = $"http://127.0.0.1:{number}/"
                    listener.Prefixes.Add endpoint
                    listener.Start()
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                    let server =
                        task {
                            for index in 1..2 do
                                let! incoming = listener.GetContextAsync().WaitAsync deadline.Token

                                Expect.equal
                                    incoming.Request.Headers["Authorization"]
                                    (if index = 1 then "Bearer first" else "Bearer rotated")
                                    "request-scoped bearer"

                                Expect.equal
                                    incoming.Request.Headers["MCP-Protocol-Version"]
                                    "2025-11-25"
                                    "protocol revision"

                                if index = 2 then
                                    Expect.equal
                                        incoming.Request.Headers["Mcp-Session-Id"]
                                        "fixture-session"
                                        "session identity is preserved"

                                use reader = new StreamReader(incoming.Request.InputStream, Encoding.UTF8)
                                let! raw = reader.ReadToEndAsync deadline.Token
                                use request = JsonDocument.Parse raw

                                let response =
                                    JsonSerializer.Serialize
                                        {| jsonrpc = "2.0"
                                           id = request.RootElement.GetProperty("id").GetInt32()
                                           result = {| answer = index |} |}

                                incoming.Response.ContentType <- "application/json"

                                if index = 1 then
                                    incoming.Response.Headers["Mcp-Session-Id"] <- "fixture-session"

                                let bytes = Encoding.UTF8.GetBytes response
                                incoming.Response.ContentLength64 <- int64 bytes.Length
                                do! incoming.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                                incoming.Response.Close()
                        }

                    let mutable bearer = "first"

                    let client =
                        McpHttpClient.connectHttp (TimeSpan.FromSeconds 4.0) 4096 endpoint (fun () -> Some bearer)

                    try
                        client.call "initialize" (dict [])
                        |> fun task -> task.GetAwaiter().GetResult() |> ignore

                        bearer <- "rotated"

                        let result =
                            client.call "tools/call" (dict []) |> fun task -> task.GetAwaiter().GetResult()

                        Expect.equal (result.GetProperty("answer").GetInt32()) 2 "second response is matched"
                        server.GetAwaiter().GetResult()
                    finally
                        client.dispose () ] ]
