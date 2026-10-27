module Galatea.App.ResponsesConnectionTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private parse value =
    JsonNode.Parse(value: string) |> nonNull

let private field (name: string) (value: JsonNode) = value[name] |> nonNull
let private text name value = (field name value).GetValue<string>()

let private user value =
    parse (JsonSerializer.Serialize {| role = "user"; content = value |})

let private assistant value =
    parse (
        JsonSerializer.Serialize
            {| id = "msg_test"
               ``type`` = "message"
               role = "assistant"
               content = value |}
    )

let private request input =
    let value =
        parse
            """{"model":"gpt-6.1-sol","stream":true,"store":false,"tool_choice":"auto","parallel_tool_calls":false,"reasoning":{"context":"all_turns"}}"""

    value["input"] <- JsonArray(input |> List.map (fun (item: JsonNode) -> item.DeepClone()) |> List.toArray)
    value

let private response id output =
    let value =
        parse """{"type":"response.completed","response":{"status":"completed"}}"""

    let result = field "response" value
    result["id"] <- ProviderJson.text id
    result["output"] <- JsonArray(output |> List.map (fun (item: JsonNode) -> item.DeepClone()) |> List.toArray)
    value.ToJsonString()

let private fixture () =
    use port = new TcpListener(IPAddress.Loopback, 0)
    port.Start()
    let number = (port.LocalEndpoint :?> IPEndPoint).Port
    let listener = new HttpListener()
    let endpoint = $"http://127.0.0.1:{number}"
    port.Stop()
    listener.Prefixes.Add(endpoint + "/")
    listener.Start()

    let config =
        (Config.parse """{"model":{"kind":"openai-chatgpt","model":"gpt-6.1-sol"}}"""
         |> ok)
            .model

    listener, { config with baseUrl = endpoint }

let private authorization token : ProviderHttp.RequestAuthorization =
    { headers =
        [ "Authorization", "Bearer " + token
          "x-openai-internal-codex-responses-lite", "true" ]
      onUnauthorized = None }

let private receive (socket: WebSocket) (token: CancellationToken) =
    task {
        let buffer = Array.zeroCreate<byte> 65536
        use message = new MemoryStream()
        let mutable complete = false

        while not complete do
            let! frame = socket.ReceiveAsync(buffer.AsMemory(), token)

            if frame.MessageType = WebSocketMessageType.Close then
                failtest "unexpected client close"

            message.Write(buffer, 0, frame.Count)
            complete <- frame.EndOfMessage

        return parse (Encoding.UTF8.GetString(message.ToArray()))
    }

let private send (socket: WebSocket) value token =
    socket.SendAsync((Utf8.encode value).AsMemory(), WebSocketMessageType.Text, true, token).AsTask()

let private invoke (pool: ResponsesTransport.Pool) config session turn auth (body: JsonNode) token =
    task {
        let mutable completed = None

        let onData raw =
            let value = ProviderJson.parse raw

            if JsonValue.optionalString value "type" = Some "response.completed" then
                completed <- ResponsesCodec.continuation config (value.GetProperty "response")
                false
            else
                ProviderHttp.checkResponseError value
                true

        do!
            pool.Read(
                config,
                SessionId.derive [ session ] |> ok,
                turn,
                auth,
                body.ToJsonString(),
                onData,
                (fun () -> completed),
                token
            )
    }

let private run (work: CancellationToken -> Task<unit>) =
    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    work deadline.Token |> fun pending -> pending.GetAwaiter().GetResult()

let private routingMetadata () =
    run (fun token ->
        task {
            let listener, config = fixture ()
            use listener = listener
            use pool = new ResponsesTransport.Pool(1)

            let server =
                task {
                    let! incoming = listener.GetContextAsync().WaitAsync token
                    let! accepted = incoming.AcceptWebSocketAsync(null)
                    use socket = accepted.WebSocket

                    for index in 0..2 do
                        let! wire = receive socket token
                        let metadata = field "client_metadata" wire

                        let route =
                            metadata["x-codex-turn-state"]
                            |> Option.ofObj
                            |> Option.map (fun value -> value.GetValue<string>())

                        Expect.equal
                            route
                            (if index = 1 then Some "route" else None)
                            "routing metadata belongs to an execution"

                        do!
                            send
                                socket
                                """{"type":"response.metadata","headers":{"X-Codex-Turn-State":["route","ignored"]}}"""
                                token

                        do! send socket (response ("resp_" + string index) []) token
                }

            do! invoke pool config "one" "call1" (authorization "a") (request []) token
            do! invoke pool config "one" "call1" (authorization "a") (request []) token
            do! invoke pool config "one" "call2" (authorization "a") (request []) token
            do! server
        })

let private routingAfterEviction () =
    run (fun token ->
        task {
            for execution, credential, expected in [ "call", "a", Some "route"; "next", "a", None; "call", "b", None ] do
                let listener, config = fixture ()
                use listener = listener
                use pool = new ResponsesTransport.Pool(1)

                let server =
                    task {
                        let! incoming = listener.GetContextAsync().WaitAsync token
                        let! accepted = incoming.AcceptWebSocketAsync(null)
                        use first = accepted.WebSocket
                        let! _ = receive first token

                        do!
                            send
                                first
                                """{"type":"response.metadata","headers":{"x-codex-turn-state":"route"}}"""
                                token

                        do! send first (response "resp_first" []) token
                        let! incoming = listener.GetContextAsync().WaitAsync token
                        Expect.isNull incoming.Request.Headers["x-codex-turn-state"] "another Session has no route"
                        let! accepted = incoming.AcceptWebSocketAsync(null)
                        use second = accepted.WebSocket
                        let! _ = receive second token
                        do! send second (response "resp_second" []) token
                        let! incoming = listener.GetContextAsync().WaitAsync token

                        Expect.equal
                            (Option.ofObj incoming.Request.Headers["x-codex-turn-state"])
                            expected
                            "route follows execution and credential across eviction"

                        let! accepted = incoming.AcceptWebSocketAsync(null)
                        use reopened = accepted.WebSocket
                        let! wire = receive reopened token
                        let metadata = field "client_metadata" wire

                        let route =
                            metadata["x-codex-turn-state"]
                            |> Option.ofObj
                            |> Option.map (fun value -> value.GetValue<string>())

                        Expect.equal route expected "request metadata uses the same route as the handshake"
                        Expect.isNull wire["previous_response_id"] "new socket has no continuation baseline"
                        do! send reopened (response "resp_new" []) token
                    }

                do! invoke pool config "first" "call" (authorization "a") (request []) token
                do! invoke pool config "other" "call" (authorization "a") (request []) token
                do! invoke pool config "first" execution (authorization credential) (request []) token
                do! server
        })

let private uncertainResponse () =
    run (fun token ->
        task {
            for partial in
                [ None
                  Some "response.reasoning_summary_text.delta"
                  Some "response.refusal.delta" ] do
                let listener, config = fixture ()
                use listener = listener
                use pool = new ResponsesTransport.Pool(1)

                let server =
                    task {
                        let! incoming = listener.GetContextAsync().WaitAsync token
                        let! accepted = incoming.AcceptWebSocketAsync(null)
                        use socket = accepted.WebSocket
                        let! _ = receive socket token

                        match partial with
                        | Some kind ->
                            do!
                                send
                                    socket
                                    (JsonSerializer.Serialize
                                        {| ``type`` = kind
                                           delta = "partial output" |})
                                    token

                            do!
                                send
                                    socket
                                    """{"type":"error","error":{"code":"previous_response_not_found","message":"rejected"}}"""
                                    token
                        | None -> socket.Abort()
                    }

                let mutable failed = false

                try
                    do! invoke pool config "one" "call" (authorization "a") (request []) token
                with
                | :? IOException
                | :? WebSocketException
                | JsonValue.InvalidJson _ -> failed <- true

                Expect.isTrue failed "uncertain or partially streamed work is not resent"
                do! server
                use noRetry = CancellationTokenSource.CreateLinkedTokenSource token
                noRetry.CancelAfter(TimeSpan.FromMilliseconds 150.)

                try
                    let! _ = listener.GetContextAsync().WaitAsync noRetry.Token
                    failtest "transport silently retried an uncertain request"
                with :? OperationCanceledException when noRetry.IsCancellationRequested ->
                    ()
        })

let private eviction () =
    run (fun token ->
        task {
            let listener, config = fixture ()
            use listener = listener
            use pool = new ResponsesTransport.Pool(1)

            let firstSocket =
                TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously)

            let server =
                task {
                    let! incoming = listener.GetContextAsync().WaitAsync token
                    let! accepted = incoming.AcceptWebSocketAsync(null)
                    use first = accepted.WebSocket
                    let! _ = receive first token
                    do! send first (response "resp_first" []) token
                    firstSocket.SetResult first
                    let! incoming = listener.GetContextAsync().WaitAsync token
                    let! accepted = incoming.AcceptWebSocketAsync(null)
                    use second = accepted.WebSocket
                    let! _ = receive second token
                    do! send second (response "resp_second" []) token
                    let buffer = Array.zeroCreate<byte> 16

                    try
                        let! frame = first.ReceiveAsync(buffer.AsMemory(), token)

                        Expect.equal
                            frame.MessageType
                            WebSocketMessageType.Close
                            "least recently used socket is closed"
                    with :? WebSocketException ->
                        ()

                    let! incoming = listener.GetContextAsync().WaitAsync token
                    let! accepted = incoming.AcceptWebSocketAsync(null)
                    use reopened = accepted.WebSocket
                    let! wire = receive reopened token
                    Expect.isNull wire["previous_response_id"] "eviction drops socket-local continuation"
                    do! send reopened (response "resp_new" []) token
                }

            do! invoke pool config "first" "call" (authorization "a") (request []) token
            let! _ = firstSocket.Task
            do! invoke pool config "second" "call" (authorization "a") (request []) token
            do! invoke pool config "first" "next" (authorization "a") (request []) token
            do! server
        })

let private fallbackAfterFailure () =
    run (fun token ->
        task {
            let listener, config = fixture ()
            use listener = listener
            use pool = new ResponsesTransport.Pool(1)

            let server =
                task {
                    let! incoming = listener.GetContextAsync().WaitAsync token
                    let! accepted = incoming.AcceptWebSocketAsync(null)
                    use socket = accepted.WebSocket
                    let! _ = receive socket token
                    do! socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "connection lost", token)
                    let! retry = listener.GetContextAsync().WaitAsync token
                    Expect.isFalse retry.Request.IsWebSocketRequest "explicit later request uses HTTP"
                    retry.Response.ContentType <- "text/event-stream"

                    do!
                        retry.Response.OutputStream.WriteAsync(
                            (Utf8.encode ("data: " + response "resp_http" [] + "\n\n")).AsMemory(),
                            token
                        )

                    retry.Response.Close()
                }

            let mutable failed = false

            try
                do! invoke pool config "one" "first" (authorization "a") (request []) token
            with
            | :? IOException
            | :? WebSocketException -> failed <- true

            Expect.isTrue failed "the uncertain request returns its failure before any retry"
            do! invoke pool config "one" "resumed" (authorization "a") (request []) token
            do! server
        })

let private fallbackAfterEviction () =
    run (fun token ->
        task {
            let listener, config = fixture ()
            use listener = listener
            use pool = new ResponsesTransport.Pool(1)

            let server =
                task {
                    for websocket in [ true; false; true; false; false ] do
                        let! incoming = listener.GetContextAsync().WaitAsync token

                        Expect.equal
                            incoming.Request.IsWebSocketRequest
                            websocket
                            "fallback survives idle cache eviction"

                        if websocket then
                            incoming.Response.StatusCode <- 426
                        else
                            incoming.Response.ContentType <- "text/event-stream"

                            do!
                                incoming.Response.OutputStream.WriteAsync(
                                    (Utf8.encode ("data: " + response "resp_http" [] + "\n\n")).AsMemory(),
                                    token
                                )

                        incoming.Response.Close()
                }

            for session in [ "one"; "two"; "one" ] do
                do! invoke pool config session "call" (authorization "a") (request []) token

            do! server
        })

let private publicRoundTrips () =
    run (fun token ->
        task {
            let listener, endpoint = fixture ()
            use listener = listener
            let key = "GALATEA_RESPONSES_" + Guid.NewGuid().ToString("N")
            Environment.SetEnvironmentVariable(key, "public-fixture")

            try
                let config =
                    (Config.parse (
                        JsonSerializer.Serialize
                            {| model =
                                {| kind = "openai-responses"
                                   model = "fixture"
                                   key_env = key |} |}
                     )
                     |> ok)
                        .model

                let config =
                    { config with
                        baseUrl = endpoint.baseUrl }

                use scope = new ProviderFactory.Scope(1)

                let limits =
                    { maxParts = 32
                      maxInlineUtf8Bytes = 16_384L
                      maxReferencedBytes = 65_536L
                      maxPreviewUtf8Bytes = 1024L }

                let content value = Content.text limits value |> ok
                let session = SessionId.derive [ "public-responses" ] |> ok

                let binding =
                    { model = config.model
                      dialect = "responses"
                      reasoningEffort = None
                      workingDirectory = "/tmp"
                      tools = set [ "sum" ]
                      readScope = []
                      writeScope = [] }

                let first =
                    { session = session
                      binding = binding
                      prefix = content "instructions"
                      purpose = ModelPurpose.Respond
                      prefixDigest = "prefix"
                      tools =
                        [ ToolContracts.declaration
                              "sum"
                              "Add"
                              "{\"type\":\"object\",\"properties\":{},\"required\":[],\"additionalProperties\":false}" ]
                      conversation = [ TranscriptItem.Input(InputSource.User, content "calculate") ]
                      envelopes = []
                      inputs = [] }

                let context =
                    { session = session
                      binding = binding
                      callId = CallId.derive [ "public-call" ] |> ok
                      executionId = CallId.derive [ "public-call" ] |> ok
                      deadline = Instant Int64.MaxValue
                      stream = ignore
                      observeUsage = ignore }

                let family = scope.Family limits (fun _ _ -> Error "No media") config

                let output =
                    parse
                        """{"id":"call-without-prefix","type":"function_call","call_id":"call_1","name":"sum","arguments":"{}","status":"completed"}"""

                let server =
                    task {
                        let! incoming = listener.GetContextAsync().WaitAsync token
                        Expect.equal incoming.Request.Headers["Authorization"] "Bearer public-fixture" "API credential"
                        Expect.isNull incoming.Request.Headers["OpenAI-Beta"] "no subscription beta"

                        Expect.isNull
                            incoming.Request.Headers["x-openai-internal-codex-responses-lite"]
                            "no Lite header"

                        let! accepted = incoming.AcceptWebSocketAsync(null)
                        use socket = accepted.WebSocket

                        for index in 0..2 do
                            let! wire = receive socket token
                            Expect.isNull wire["stream"] "public WebSocket excludes HTTP streaming flag"
                            Expect.isNull wire["client_metadata"] "no subscription metadata"
                            Expect.isNull wire["instructions"] "developer item owns instructions"
                            Expect.isNull ((field "reasoning" wire)["context"]) "no Lite reasoning mode"

                            Expect.equal
                                ((field "max_output_tokens" wire).GetValue<int64>())
                                config.maxOutputTokens
                                "public output budget"

                            Expect.equal
                                (text "type" ((field "tools" wire)[0] |> nonNull))
                                "function"
                                "flat public tools"

                            let input = (field "input" wire).AsArray()

                            if index = 1 then
                                Expect.equal
                                    (text "previous_response_id" wire)
                                    "resp_public"
                                    "confirmed response reused"

                                Expect.equal input.Count 2 "only result and new input"

                                Expect.equal
                                    (text "type" (nonNull input[0]))
                                    "function_call_output"
                                    "result starts delta"
                            else
                                Expect.isNull
                                    wire["previous_response_id"]
                                    "first request and changed prefix use full history"

                                Expect.equal (text "role" (nonNull input[0])) "developer" "instructions in input"

                            do! send socket (response "resp_public" [ output ]) token
                    }

                let! outcome = (family binding).turn context first token

                let accepted =
                    match outcome with
                    | CallOutcome.Returned value -> value
                    | value -> failtestf "Unexpected public outcome: %A" value

                let following =
                    { first with
                        conversation =
                            first.conversation
                            @ (Admission.items limits first.tools accepted |> Transcript.response)
                            @ [ TranscriptItem.ToolResult("call_1", content "42")
                                TranscriptItem.Input(InputSource.User, content "explain") ]
                        envelopes = accepted.envelope |> Option.toList }

                let! second = (family binding).turn context following token

                let! changed =
                    (family binding).turn
                        context
                        { following with
                            prefix = content "changed" }
                        token

                for outcome in [ second; changed ] do
                    match outcome with
                    | CallOutcome.Returned _ -> ()
                    | value -> failtestf "Unexpected public outcome: %A" value

                do! server
            finally
                Environment.SetEnvironmentVariable(key, null)
        })

let private publicHttpFallback () =
    for status in [ 404; 405; 426; 0 ] do
        run (fun token ->
            task {
                let listener, endpoint = fixture ()
                use listener = listener

                let config =
                    (Config.parse """{"model":{"kind":"openai-responses","model":"fixture","key_env":"UNUSED"}}"""
                     |> ok)
                        .model

                let config =
                    { config with
                        baseUrl = endpoint.baseUrl
                        capabilities =
                            { config.capabilities with
                                websockets = status <> 0 } }

                use pool = new ResponsesTransport.Pool(1)

                let auth =
                    { authorization "public" with
                        headers = [ "Authorization", "Bearer public" ] }

                let server =
                    task {
                        if status <> 0 then
                            let! upgrade = listener.GetContextAsync().WaitAsync token
                            Expect.isTrue upgrade.Request.IsWebSocketRequest "upgrade attempted first"
                            upgrade.Response.StatusCode <- status
                            upgrade.Response.Close()

                        for _ in 1..2 do
                            let! incoming = listener.GetContextAsync().WaitAsync token
                            Expect.equal incoming.Request.HttpMethod "POST" "HTTP fallback stays selected"

                            Expect.isNull
                                incoming.Request.Headers["Content-Encoding"]
                                "public payload is not compressed"

                            Expect.isNull incoming.Request.Headers["x-codex-turn-state"] "no subscription route"
                            use reader = new StreamReader(incoming.Request.InputStream)
                            let! raw = reader.ReadToEndAsync token
                            let wire = parse raw
                            Expect.isNull wire["client_metadata"] "no subscription metadata in SSE body"
                            Expect.isTrue ((field "stream" wire).GetValue<bool>()) "SSE requests streaming"
                            incoming.Response.ContentType <- "text/event-stream"
                            let bytes = Utf8.encode ("data: " + response "resp_http" [] + "\n\n")
                            do! incoming.Response.OutputStream.WriteAsync(bytes.AsMemory(), token)
                            incoming.Response.Close()
                    }

                for _ in 1..2 do
                    do! invoke pool config "public-fallback" "call" auth (request [ user "hi" ]) token

                do! server
            })

let tests =
    testList
        "responses connections"
        [ testList
              "integration"
              [ testCase
                    "public adapters reuse sockets and confirmed native output without Lite fields"
                    publicRoundTrips
                testCase "WebSocket status_code 401 shares the single authorization recovery allowance"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(1)
                            let mutable refreshes = 0

                            let server =
                                task {
                                    for index in 0..1 do
                                        let! incoming = listener.GetContextAsync().WaitAsync token
                                        let! accepted = incoming.AcceptWebSocketAsync(null)
                                        use socket = accepted.WebSocket
                                        let! _ = receive socket token

                                        if index = 0 then
                                            do!
                                                send
                                                    socket
                                                    """{"type":"error","status_code":401,"error":{"type":"authentication_error","message":"expired"}}"""
                                                    token
                                        else
                                            do! send socket (response "resp_retry" []) token
                                }

                            let authorize _ =
                                Task.FromResult
                                    { authorization (string refreshes) with
                                        onUnauthorized =
                                            Some(fun action _ ->
                                                Expect.equal
                                                    action
                                                    ProviderHttp.RecoverRejection
                                                    "one recoverable rejection"

                                                refreshes <- refreshes + 1
                                                Task.FromResult true) }

                            do!
                                ProviderHttp.withAuthorizationRecovery
                                    authorize
                                    (fun auth -> invoke pool config "one" "call" auth (request []) token)
                                    token

                            do! server
                            Expect.equal refreshes 1 "status_code invokes credential recovery once"
                        })
                testCase "ended Sessions release their socket and routing state"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(1)

                            let server =
                                task {
                                    for index in 0..1 do
                                        let! incoming = listener.GetContextAsync().WaitAsync token
                                        let! accepted = incoming.AcceptWebSocketAsync(null)
                                        use socket = accepted.WebSocket
                                        let! wire = receive socket token

                                        Expect.isNull
                                            (field "client_metadata" wire).["x-codex-turn-state"]
                                            "forgotten routes cannot reappear"

                                        Expect.isNull
                                            wire["previous_response_id"]
                                            "forgotten continuations cannot reappear"

                                        do!
                                            send
                                                socket
                                                """{"type":"response.metadata","headers":{"x-codex-turn-state":"route"}}"""
                                                token

                                        do! send socket (response ("resp_" + string index) []) token
                                        let buffer = Array.zeroCreate<byte> 16

                                        try
                                            let! _ = socket.ReceiveAsync(buffer.AsMemory(), token)
                                            ()
                                        with :? WebSocketException ->
                                            ()
                                }

                            for _ in 0..1 do
                                do! invoke pool config "ended" "call" (authorization "a") (request []) token
                                pool.ForgetSession(SessionId.derive [ "ended" ] |> ok)

                            do! server
                        })
                testCase "public endpoints can select SSE or reject WebSocket upgrades" publicHttpFallback
                testCase "a later explicit request uses HTTP after an uncertain WebSocket failure" fallbackAfterFailure
                testCase "Session HTTP fallback survives idle cache eviction" fallbackAfterEviction
                testCase "WebSocket routing metadata does not cross executions" routingMetadata
                testCase "routing survives socket eviction within its execution and credential" routingAfterEviction
                testCase "uncertain or partially streamed requests are never silently resent" uncertainResponse
                testCase "idle sockets are bounded and eviction discards continuation" eviction
                testCase "incremental requests require matching properties and the complete confirmed prefix"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(2)
                            let seen = ResizeArray<JsonNode>()
                            let answer = assistant "answer"

                            let server =
                                task {
                                    let! incoming = listener.GetContextAsync().WaitAsync token
                                    let! accepted = incoming.AcceptWebSocketAsync(null)
                                    use socket = accepted.WebSocket

                                    for index in 0..5 do
                                        let! wire = receive socket token
                                        seen.Add wire

                                        do!
                                            send
                                                socket
                                                (response
                                                    ("resp_" + string index)
                                                    (if index = 0 then [ answer ] else []))
                                                token
                                }

                            let call = invoke pool config "one" "turn" (authorization "a")
                            let first = request [ user "first" ]
                            do! call first token
                            let second = request [ user "first"; answer; user "next" ]
                            do! call second token
                            do! call second token
                            let changed = second.DeepClone()
                            changed["model"] <- ProviderJson.text "gpt-6-astra"
                            do! call changed token
                            let rewritten = request [ user "rewritten"; answer; user "next" ]
                            do! call rewritten token
                            do! call (request [ user "summary" ]) token
                            do! server
                            Expect.equal (text "previous_response_id" seen[1]) "resp_0" "link to confirmed response"
                            Expect.equal ((field "input" seen[1]).AsArray().Count) 1 "send only new input"

                            Expect.equal
                                ((field "input" seen[2]).AsArray().Count)
                                0
                                "equal baseline permits an empty delta"

                            for index in [ 0; 3; 4; 5 ] do
                                Expect.isNull
                                    (seen[index]["previous_response_id"])
                                    "changed properties or history force a full request"

                            Expect.equal
                                ((field "input" seen[3]).AsArray().Count)
                                3
                                "model change retains full history"
                        })

                testCase "an explicitly rejected continuation reconnects once with full input"
                <| fun () ->
                    run (fun token ->
                        task {
                            for code in [ "previous_response_not_found"; "websocket_connection_limit_reached" ] do
                                let listener, config = fixture ()
                                use listener = listener
                                use pool = new ResponsesTransport.Pool(1)

                                let server =
                                    task {
                                        let! incoming = listener.GetContextAsync().WaitAsync token
                                        let! accepted = incoming.AcceptWebSocketAsync(null)
                                        use socket = accepted.WebSocket
                                        let! _ = receive socket token
                                        do! send socket (response "resp_first" []) token
                                        let! delta = receive socket token

                                        Expect.equal
                                            (text "previous_response_id" delta)
                                            "resp_first"
                                            "initial continuation"

                                        do!
                                            send
                                                socket
                                                ("{\"type\":\"error\",\"error\":{\"code\":\""
                                                 + code
                                                 + "\",\"message\":\"rejected\"}}")
                                                token

                                        let! incoming = listener.GetContextAsync().WaitAsync token
                                        let! accepted = incoming.AcceptWebSocketAsync(null)
                                        use replacement = accepted.WebSocket
                                        let! full = receive replacement token

                                        Expect.isNull
                                            full["previous_response_id"]
                                            "fresh connection has no continuation"

                                        Expect.equal
                                            ((field "input" full).AsArray().Count)
                                            2
                                            "recover from locally retained full input"

                                        do! send replacement (response "resp_recovered" []) token
                                    }

                                let call = invoke pool config "one" "turn" (authorization "a")
                                do! call (request [ user "first" ]) token
                                do! call (request [ user "first"; user "next" ]) token
                                do! server
                        })

                testCase "authentication changes reconnect without reusing response state"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(2)

                            let server =
                                task {
                                    for bearer in [ "a"; "b" ] do
                                        let! incoming = listener.GetContextAsync().WaitAsync token

                                        Expect.equal
                                            incoming.Request.Headers["Authorization"]
                                            ("Bearer " + bearer)
                                            "new handshake uses current credential"

                                        let! accepted = incoming.AcceptWebSocketAsync(null)
                                        use socket = accepted.WebSocket
                                        let! full = receive socket token

                                        Expect.isNull
                                            full["previous_response_id"]
                                            "credential changes discard continuation"

                                        do! send socket (response ("resp_" + bearer) []) token
                                }

                            let body = request [ user "first" ]
                            do! invoke pool config "one" "turn" (authorization "a") body token
                            do! invoke pool config "one" "turn" (authorization "b") body token
                            do! server
                        })

                testCase "HTTP fallback persists and routing state does not cross model calls"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(2)

                            let server =
                                task {
                                    let! upgrade = listener.GetContextAsync().WaitAsync token
                                    Expect.isTrue upgrade.Request.IsWebSocketRequest "first request tries WebSocket"
                                    upgrade.Response.StatusCode <- 426
                                    upgrade.Response.Close()

                                    for index in 0..2 do
                                        let! incoming = listener.GetContextAsync().WaitAsync token
                                        Expect.isFalse incoming.Request.IsWebSocketRequest "fallback remains HTTP"

                                        Expect.equal
                                            (incoming.Request.Headers["x-codex-turn-state"] |> Option.ofObj)
                                            (if index = 1 then Some "route" else None)
                                            "routing belongs to one model call"

                                        incoming.Response.Headers.Add("x-codex-turn-state", "route")
                                        incoming.Response.ContentType <- "text/event-stream"
                                        let bytes = Utf8.encode ("data: " + response "resp_http" [] + "\n\n")
                                        do! incoming.Response.OutputStream.WriteAsync(bytes.AsMemory(), token)
                                        incoming.Response.Close()
                                }

                            let call turn =
                                invoke pool config "one" turn (authorization "a") (request []) token

                            do! call "call1"
                            do! call "call1"
                            do! call "call2"
                            do! server
                        })

                testCase "cancellation retires the socket and cannot establish a continuation"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(1)
                            use cancelled = CancellationTokenSource.CreateLinkedTokenSource token

                            let server =
                                task {
                                    let! incoming = listener.GetContextAsync().WaitAsync token
                                    let! accepted = incoming.AcceptWebSocketAsync(null)
                                    use socket = accepted.WebSocket
                                    let! _ = receive socket token
                                    cancelled.Cancel()
                                    let! incoming = listener.GetContextAsync().WaitAsync token
                                    let! accepted = incoming.AcceptWebSocketAsync(null)
                                    use replacement = accepted.WebSocket
                                    let! full = receive replacement token
                                    Expect.isNull full["previous_response_id"] "cancelled work cannot be a baseline"
                                    do! send replacement (response "resp_new" []) token
                                }

                            try
                                do!
                                    invoke
                                        pool
                                        config
                                        "one"
                                        "cancelled"
                                        (authorization "a")
                                        (request [])
                                        cancelled.Token

                                failtest "request should be cancelled"
                            with :? OperationCanceledException ->
                                ()

                            do! invoke pool config "one" "retry" (authorization "a") (request []) token
                            do! server
                        })

                testCase "overlapping Sessions use separate sockets and the host disposes idle connections"
                <| fun () ->
                    run (fun token ->
                        task {
                            let listener, config = fixture ()
                            use listener = listener
                            use pool = new ResponsesTransport.Pool(2)

                            let closed =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let server =
                                task {
                                    let handlers = ResizeArray<Task>()

                                    for _ in 1..2 do
                                        let! incoming = listener.GetContextAsync().WaitAsync token
                                        let! accepted = incoming.AcceptWebSocketAsync(null)

                                        let handler =
                                            task {
                                                use socket = accepted.WebSocket
                                                let! full = receive socket token

                                                Expect.isNull
                                                    full["previous_response_id"]
                                                    "Session starts without another Session's response"

                                                do! send socket (response "resp_same" []) token
                                                let buffer = Array.zeroCreate<byte> 16

                                                try
                                                    let! frame = socket.ReceiveAsync(buffer.AsMemory(), token)

                                                    Expect.equal
                                                        frame.MessageType
                                                        WebSocketMessageType.Close
                                                        "host closes socket"
                                                with :? WebSocketException ->
                                                    ()
                                            }

                                        handlers.Add handler

                                    do! Task.WhenAll handlers
                                    closed.SetResult()
                                }

                            let a = invoke pool config "a" "call" (authorization "a") (request []) token
                            let b = invoke pool config "b" "call" (authorization "a") (request []) token
                            let! _ = Task.WhenAll [| a; b |]
                            (pool :> IDisposable).Dispose()
                            do! closed.Task.WaitAsync token
                            do! server
                        }) ] ]
