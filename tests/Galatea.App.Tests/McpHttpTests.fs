module Galatea.App.McpHttpTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Tools
open Expecto

let private reverseReplyCase status malformed toolFailed =
    task {
        use port = new TcpListener(IPAddress.Loopback, 0)
        port.Start()
        let number = (port.LocalEndpoint :?> IPEndPoint).Port
        port.Stop()
        use listener = new HttpListener()
        let endpoint = $"http://127.0.0.1:{number}/"
        listener.Prefixes.Add endpoint
        listener.Start()
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)

        let incoming () =
            task {
                let! context = listener.GetContextAsync().WaitAsync deadline.Token
                use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
                let! raw = reader.ReadToEndAsync deadline.Token
                use json = JsonDocument.Parse raw
                return context, json.RootElement.Clone()
            }

        let write (response: HttpListenerResponse) text =
            task {
                let bytes = Encoding.UTF8.GetBytes(text: string)
                do! response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                do! response.OutputStream.FlushAsync deadline.Token
            }

        let initialize () =
            task {
                let! context, request = incoming ()
                Expect.equal (request.GetProperty("method").GetString()) "initialize" "session initialization"
                context.Response.ContentType <- "application/json"
                context.Response.Headers["Mcp-Session-Id"] <- "fixture-session"

                do!
                    write
                        context.Response
                        (JsonSerializer.Serialize
                            {| jsonrpc = "2.0"
                               id = request.GetProperty("id")
                               result =
                                {| protocolVersion = "2025-11-25"
                                   capabilities = {| tools = dict [] |}
                                   serverInfo = {| name = "fixture"; version = "1" |} |} |})

                context.Response.Close()
            }

        let result =
            JsonSerializer.SerializeToElement
                {| content =
                    [| {| ``type`` = "text"
                          text = "completed" |} |]
                   isError = toolFailed |}

        let server =
            task {
                do! initialize ()
                let! context, request = incoming ()
                Expect.equal (request.GetProperty("method").GetString()) "tools/call" "original tool call"
                context.Response.ContentType <- "text/event-stream"
                context.Response.SendChunked <- true
                do! write context.Response "data: {\"jsonrpc\":\"2.0\",\"id\":\"ping\",\"method\":\"ping\"}\n\n"
                let! reverse, reverseRequest = incoming ()
                Expect.equal (reverseRequest.GetProperty("id").GetString()) "ping" "reverse response identity"
                Expect.isTrue (reverseRequest.TryGetProperty("result") |> fst) "ping receives a result"

                let terminal =
                    if malformed then
                        "{broken"
                    else
                        JsonSerializer.Serialize
                            {| jsonrpc = "2.0"
                               id = request.GetProperty("id")
                               result = result |}

                do! write context.Response ("data: " + terminal + "\n\n")
                context.Response.Close()

                if status = 0 then
                    // Keep the reverse response open beyond the caller's deadline.
                    do! Task.Delay(1500, deadline.Token)
                    reverse.Response.Abort()
                else
                    reverse.Response.StatusCode <- status
                    reverse.Response.ContentLength64 <- 0L
                    reverse.Response.Close()

                if status = 404 && not malformed then
                    do! initialize ()
                    let! initialized, notification = incoming ()

                    Expect.equal
                        (notification.GetProperty("method").GetString())
                        "notifications/initialized"
                        "new session becomes ready"

                    initialized.Response.StatusCode <- 202
                    initialized.Response.ContentLength64 <- 0L
                    initialized.Response.Close()

                if not malformed && status <> 500 then
                    let! later, request = incoming ()

                    Expect.equal
                        (request.GetProperty("method").GetString())
                        "tools/list"
                        "only the new request runs after recovery"

                    later.Response.ContentType <- "application/json"

                    do!
                        write
                            later.Response
                            (JsonSerializer.Serialize
                                {| jsonrpc = "2.0"
                                   id = request.GetProperty("id")
                                   result = {| tools = ([||]: obj[]) |} |})

                    later.Response.Close()
            }

        let client =
            McpHttpClient.connectHttp (TimeSpan.FromSeconds 1.0) 4096 endpoint (fun () -> None)

        try
            do!
                (task {
                    let! _ = client.call "initialize" (dict []) Threading.CancellationToken.None
                    return ()
                })

            if malformed then
                do!
                    (Galatea.TestSupport.throwsTask<InvalidDataException>
                        (fun () ->
                            task {
                                let! _ = client.call "tools/call" (dict []) Threading.CancellationToken.None
                                return ()
                            })
                        "stream failure keeps its classification even if the reverse reply fails")
            else
                let! actual = (client.call "tools/call" (dict []) Threading.CancellationToken.None)

                Expect.equal
                    (actual.GetRawText())
                    (result.GetRawText())
                    "confirmed result survives reverse response failure"

                if status <> 500 then
                    do!
                        (task {
                            let! _ = client.call "tools/list" (dict []) Threading.CancellationToken.None
                            return ()
                        })
                else
                    do!
                        (Galatea.TestSupport.throwsTask<ObjectDisposedException>
                            (fun () ->
                                task {
                                    let! _ = client.call "tools/list" (dict []) Threading.CancellationToken.None
                                    return ()
                                })
                            "failed transport is closed before the next call")

            return! server
        finally
            client.dispose ()
    }

let private cancelWithPendingReverseRequest () =
    task {
        use port = new TcpListener(IPAddress.Loopback, 0)
        port.Start()
        let number = (port.LocalEndpoint :?> IPEndPoint).Port
        port.Stop()
        use listener = new HttpListener()
        let endpoint = $"http://127.0.0.1:{number}/"
        listener.Prefixes.Add endpoint
        listener.Start()
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        use cancelled = new CancellationTokenSource()

        let receive () =
            task {
                let! context = listener.GetContextAsync().WaitAsync(deadline.Token)
                use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
                use document = JsonDocument.Parse(reader.ReadToEnd())
                return context, document.RootElement.Clone()
            }

        let write (context: HttpListenerContext) (text: string) =
            let bytes = Encoding.UTF8.GetBytes text
            context.Response.OutputStream.Write(bytes, 0, bytes.Length)
            context.Response.OutputStream.Flush()

        let reply (context: HttpListenerContext, request: JsonElement) =
            context.Response.ContentType <- "application/json"
            context.Response.Headers["Mcp-Session-Id"] <- "fixture"

            write
                context
                (JsonSerializer.Serialize
                    {| jsonrpc = "2.0"
                       id = request.GetProperty("id")
                       result = {| answer = "ok" |} |})

            context.Response.Close()

        let result (call: Task<JsonElement>) =
            task { return! call.WaitAsync(deadline.Token) }

        let client =
            McpHttpClient.connectHttp (TimeSpan.FromSeconds 8.) 4096 endpoint (fun () -> None)

        try
            let initial = client.call "initialize" (dict []) deadline.Token
            let! awaited9 = receive ()
            reply (awaited9)
            let! awaited10 = result initial
            awaited10 |> ignore
            let first = client.call "tools/call" (dict []) cancelled.Token
            let! firstContext, firstRequest = receive ()
            firstContext.Response.ContentType <- "text/event-stream"
            firstContext.Response.SendChunked <- true
            write firstContext "data: {\"jsonrpc\":\"2.0\",\"id\":\"ping\",\"method\":\"ping\"}\n\n"
            let! reverse, _ = receive ()
            let second = client.call "tools/call" (dict []) deadline.Token
            let! secondRequest = receive ()
            cancelled.Cancel()

            do!
                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                    (fun () ->
                        task {
                            let! _ = result first
                            return ()
                        })
                    "the caller receives its cancellation")

            Expect.isFalse (client.isClosed ()) "cancelling a reverse POST does not close the mount"
            let! notification, request = receive ()

            Expect.equal
                (request.GetProperty("method").GetString())
                "notifications/cancelled"
                "the server is told to stop"

            Expect.equal
                (request.GetProperty("params").GetProperty("requestId").GetInt32())
                (firstRequest.GetProperty("id").GetInt32())
                "only the cancelled request is named"

            notification.Response.StatusCode <- 202
            notification.Response.ContentLength64 <- 0L
            notification.Response.Close()
            reply secondRequest
            let! awaited16 = result second
            Expect.equal ((awaited16).GetProperty("answer").GetString()) "ok" "the concurrent call still completes"
            Expect.isFalse (client.isClosed ()) "the mount remains available"
            reverse.Response.Abort()
            return firstContext.Response.Abort()
        finally
            client.dispose ()
    }

let private sessionRecoveryCase reuseId =
    task {
        use port = new TcpListener(IPAddress.Loopback, 0)
        port.Start()
        let number = (port.LocalEndpoint :?> IPEndPoint).Port
        port.Stop()
        use listener = new HttpListener()
        let endpoint = $"http://127.0.0.1:{number}/"
        listener.Prefixes.Add endpoint
        listener.Start()
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        use cancelled = new CancellationTokenSource()

        let client =
            McpHttpClient.connectHttp (TimeSpan.FromSeconds 8.) 4096 endpoint (fun () -> None)

        let currentId = if reuseId then "old" else "new"

        let receive () =
            task {
                let! context = listener.GetContextAsync().WaitAsync(deadline.Token)
                use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
                use document = JsonDocument.Parse(reader.ReadToEnd())
                return context, document.RootElement.Clone()
            }

        let write (context: HttpListenerContext) (text: string) =
            let bytes = Encoding.UTF8.GetBytes text
            context.Response.OutputStream.Write(bytes, 0, bytes.Length)
            context.Response.OutputStream.Flush()

        let reply (context: HttpListenerContext, request: JsonElement) session result =
            context.Response.ContentType <- "application/json"
            context.Response.Headers["Mcp-Session-Id"] <- session

            write
                context
                (JsonSerializer.Serialize
                    {| jsonrpc = "2.0"
                       id = request.GetProperty("id")
                       result = result |})

            context.Response.Close()

        let empty (context: HttpListenerContext) status =
            context.Response.StatusCode <- status
            context.Response.ContentLength64 <- 0L
            context.Response.Close()

        let initialize incoming session =
            reply
                incoming
                session
                {| protocolVersion = "2025-11-25"
                   capabilities = {| tools = dict [] |}
                   serverInfo = {| name = "fixture"; version = "1" |} |}

        let result (call: Task<JsonElement>) =
            task {
                let! _ = call.WaitAsync(deadline.Token)
                return ()
            }

        let expired call =

            Galatea.TestSupport.throwsTask<McpSessionExpiredException>

                (fun () -> task { return! result call })

                "the expired request is not retried"

        try
            let first = client.call "initialize" (dict []) deadline.Token
            let! awaited20 = receive ()
            initialize (awaited20) "old"
            do! result first

            let start token =
                task {
                    let call = client.call "tools/call" (dict []) token
                    let! awaited22 = receive ()
                    return call, awaited22
                }

            let! awaited23 = start deadline.Token
            let first, (firstContext, _) = awaited23
            let! awaited24 = start deadline.Token
            let late404, (late404Context, _) = awaited24
            let! lateSuccess, successRequest = start deadline.Token
            let! lateCancel, _ = start cancelled.Token
            let! awaited27 = start deadline.Token
            let reverse, (reverseContext, reverseRequest) = awaited27
            empty firstContext 404
            do! expired first
            let replacement = client.call "tools/call" (dict []) deadline.Token
            let! awaited28 = receive ()
            initialize (awaited28) currentId
            let! initialized, notification = receive ()

            Expect.equal
                (notification.GetProperty("method").GetString())
                "notifications/initialized"
                "replacement handshake"

            empty initialized 202
            let! awaited30 = receive ()
            reply (awaited30) currentId {| answer = "replacement" |}
            do! result replacement
            reply successRequest "old" {| answer = "late success" |}
            do! result lateSuccess
            reverseContext.Response.ContentType <- "text/event-stream"
            reverseContext.Response.Headers["Mcp-Session-Id"] <- "old"
            reverseContext.Response.SendChunked <- true
            write reverseContext "data: {\"jsonrpc\":\"2.0\",\"id\":\"ping\",\"method\":\"ping\"}\n\n"
            let! reverseReply, _ = receive ()
            Expect.equal reverseReply.Request.Headers["Mcp-Session-Id"] "old" "reverse response uses the old session"
            empty reverseReply 202

            let terminal =
                JsonSerializer.Serialize
                    {| jsonrpc = "2.0"
                       id = reverseRequest.GetProperty("id")
                       result = {| answer = "reverse" |} |}

            write reverseContext ("data: " + terminal + "\n\n")
            reverseContext.Response.Close()
            do! result reverse
            cancelled.Cancel()

            do!
                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                    (fun () -> task { return! result lateCancel })
                    "the original call is cancelled")

            let! cancellation, notification = receive ()

            Expect.equal
                (notification.GetProperty("method").GetString())
                "notifications/cancelled"
                "cancellation is delivered"

            Expect.equal cancellation.Request.Headers["Mcp-Session-Id"] "old" "cancellation uses the original session"
            empty cancellation 404
            empty late404Context 404
            do! expired late404
            let! awaited37 = start deadline.Token
            let next, (context, request) = awaited37

            Expect.equal
                (request.GetProperty("method").GetString())
                "tools/call"
                "late failures do not initialize another session"

            Expect.equal context.Request.Headers["Mcp-Session-Id"] currentId "the replacement remains current"
            reply (context, request) currentId {| answer = "still current" |}
            return! result next
        finally
            client.dispose ()
    }

let tests =
    testList
        "MCP HTTP"
        [ testList
              "integration"
              [ testCaseTask "each POST uses the selected bearer and session binding"
                <| fun () ->
                    task {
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
                            do!
                                (task {
                                    let! _ = client.call "initialize" (dict []) Threading.CancellationToken.None
                                    return ()
                                })

                            bearer <- "rotated"
                            let! result = (client.call "tools/call" (dict []) Threading.CancellationToken.None)
                            Expect.equal (result.GetProperty("answer").GetInt32()) 2 "second response is matched"
                            do! server
                        finally
                            client.dispose ()
                    }
                testCaseTask "a slow HTTP tool call does not block another call on the same session"
                <| fun () ->
                    task {
                        use port = new TcpListener(IPAddress.Loopback, 0)
                        port.Start()
                        let number = (port.LocalEndpoint :?> IPEndPoint).Port
                        port.Stop()
                        use listener = new HttpListener()
                        let endpoint = $"http://127.0.0.1:{number}/"
                        listener.Prefixes.Add endpoint
                        listener.Start()
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                        let receive () =
                            task {
                                let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
                                let! raw = reader.ReadToEndAsync deadline.Token
                                use json = JsonDocument.Parse raw
                                return context, json.RootElement.GetProperty("id").GetInt32()
                            }

                        let reply (context: HttpListenerContext) (id: int) (answer: string) =
                            task {
                                let bytes =
                                    Encoding.UTF8.GetBytes(
                                        JsonSerializer.Serialize
                                            {| jsonrpc = "2.0"
                                               id = id
                                               result = {| answer = answer |} |}
                                    )

                                context.Response.ContentType <- "application/json"
                                context.Response.Headers["Mcp-Session-Id"] <- "fixture-session"
                                context.Response.ContentLength64 <- int64 bytes.Length
                                do! context.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                                context.Response.Close()
                            }

                        let server =
                            task {
                                let! initialized, id = receive ()
                                do! reply initialized id "initialized"
                                // The first call stays open until the second one arrives.
                                let! slow, slowId = receive ()
                                let! fast, fastId = receive ()
                                do! reply fast fastId "fast"
                                do! reply slow slowId "slow"
                            }

                        let client =
                            McpHttpClient.connectHttp (TimeSpan.FromSeconds 4.0) 4096 endpoint (fun () -> None)

                        try
                            do!
                                (task {
                                    let! _ = client.call "initialize" (dict []) CancellationToken.None
                                    return ()
                                })

                            let! answers =
                                [ client.call "tools/call" (dict []) CancellationToken.None
                                  client.call "tools/call" (dict []) CancellationToken.None ]
                                |> List.map (fun call ->
                                    task {
                                        let! awaited43 = call
                                        return awaited43.GetProperty("answer").GetString()
                                    })
                                |> Task.WhenAll

                            Expect.equal
                                (Set.ofArray answers)
                                (set [ "fast"; "slow" ])
                                "both concurrent calls receive their own result"

                            do! server
                        finally
                            client.dispose ()
                    }
                testCaseTask "late HTTP responses and cancellation stay with their original session"
                <| fun () ->
                    task {
                        for reuseId in [ false; true ] do
                            do! sessionRecoveryCase reuseId
                    }
                testCaseTask "HTTP cancellation with a pending reverse request preserves concurrent calls"
                <| cancelWithPendingReverseRequest
                testCaseTask "a cancelled HTTP call tells the server to stop"
                <| fun () ->
                    task {
                        use port = new TcpListener(IPAddress.Loopback, 0)
                        port.Start()
                        let number = (port.LocalEndpoint :?> IPEndPoint).Port
                        port.Stop()
                        use listener = new HttpListener()
                        let endpoint = $"http://127.0.0.1:{number}/"
                        listener.Prefixes.Add endpoint
                        listener.Start()
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                        let receive () =
                            task {
                                let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
                                let! raw = reader.ReadToEndAsync deadline.Token
                                use json = JsonDocument.Parse raw
                                return context, json.RootElement.Clone()
                            }

                        let server =
                            task {
                                let! initialized, request = receive ()
                                initialized.Response.ContentType <- "application/json"
                                initialized.Response.Headers["Mcp-Session-Id"] <- "fixture-session"

                                let bytes =
                                    Encoding.UTF8.GetBytes(
                                        JsonSerializer.Serialize
                                            {| jsonrpc = "2.0"
                                               id = request.GetProperty("id").GetInt32()
                                               result = {| ready = true |} |}
                                    )

                                do! initialized.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                                initialized.Response.Close()
                                // The tool call stays open; the cancellation notice arrives on a separate POST.
                                let! _, call = receive ()
                                let! notice, cancelled = receive ()
                                notice.Response.StatusCode <- 202
                                notice.Response.ContentLength64 <- 0L
                                notice.Response.Close()
                                return call, cancelled
                            }

                        let client =
                            McpHttpClient.connectHttp (TimeSpan.FromSeconds 4.0) 4096 endpoint (fun () -> None)

                        try
                            do!
                                (task {
                                    let! _ = client.call "initialize" (dict []) CancellationToken.None
                                    return ()
                                })

                            use stop = new CancellationTokenSource(TimeSpan.FromMilliseconds 200.)

                            do!
                                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                    (fun () ->
                                        task {
                                            let! _ = client.call "tools/call" (dict []) stop.Token
                                            return ()
                                        })
                                    "the caller stops waiting")

                            let! call, cancelled = server

                            Expect.equal
                                (cancelled.GetProperty("method").GetString())
                                "notifications/cancelled"
                                "the server is told the request was cancelled"

                            Expect.equal
                                (cancelled.GetProperty("params").GetProperty("requestId").GetInt32())
                                (call.GetProperty("id").GetInt32())
                                "the notice names the cancelled request"
                        finally
                            client.dispose ()
                    }
                testCaseTask "reverse reply failures preserve confirmed tool results and session recovery"
                <| fun () ->
                    task {
                        for status in [ 202; 404; 500; 0 ] do
                            for toolFailed in [ false; true ] do
                                do! reverseReplyCase status false toolFailed
                    }
                testCaseTask "malformed streams cancel reverse replies and retain their own failure"
                <| fun () ->
                    task {
                        for status in [ 404; 0 ] do
                            do! reverseReplyCase status true false
                    } ] ]
