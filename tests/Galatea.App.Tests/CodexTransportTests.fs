module Galatea.App.CodexTransportTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private auth user =
    let payload =
        "{\"https://api.openai.com/auth\":{\"chatgpt_user_id\":\""
        + user
        + "\",\"chatgpt_plan_type\":\"plus\"}}"

    let jwt =
        "header."
        + Convert.ToBase64String(Encoding.UTF8.GetBytes payload).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        + ".signature"

    JsonSerializer.Serialize
        {| auth_mode = "chatgpt"
           last_refresh = DateTimeOffset.UtcNow.ToString("O")
           tokens =
            {| id_token = jwt
               access_token = "fixture-access"
               refresh_token = "fixture-refresh"
               account_id = "fixture-account" |} |}

let private completedEvent =
    """{"type":"response.completed","response":{"status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1}}}"""

let private fixtureListener () =
    use port = new TcpListener(IPAddress.Loopback, 0)
    port.Start()
    let number = (port.LocalEndpoint :?> IPEndPoint).Port
    port.Stop()
    let listener = new HttpListener()
    let endpoint = $"http://127.0.0.1:{number}"
    listener.Prefixes.Add(endpoint + "/")
    listener.Start()
    listener, endpoint

let private fixtureAuthSource refresh =
    let path =
        Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N") + ".json")

    File.WriteAllText(path, auth "fixture-user")

    try
        let source = CodexAuth.createSourceWith refresh path "fixture" |> Option.get
        path, source
    with error ->
        File.Delete path
        raise error

let private fallbackRecovery secondHttpStatus =
    let listener, endpoint = fixtureListener ()
    use listener = listener
    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
    let mutable refreshes = 0
    let requests = ResizeArray<string * string>()
    let bodies = ResizeArray<string>()

    let refresh (current: CodexAuth.Tokens) _ =
        refreshes <- refreshes + 1

        Task.FromResult(
            CodexAuth.Refreshed
                { current with
                    accessToken = "fixture-replacement"
                    refreshToken = "fixture-rotated"
                    refreshAfter = Some(DateTimeOffset.UtcNow.AddHours 1.0) }
        )

    let authPath, source = fixtureAuthSource refresh

    try
        let server =
            task {
                for index in 1..4 do
                    let! incoming = listener.GetContextAsync().WaitAsync deadline.Token

                    let bearer =
                        incoming.Request.Headers["Authorization"]
                        |> Option.ofObj
                        |> Option.defaultValue ""

                    requests.Add(incoming.Request.HttpMethod, bearer)

                    if index % 2 = 1 then
                        incoming.Response.StatusCode <- 426
                        incoming.Response.Close()
                    else
                        use compressed = new MemoryStream()
                        do! incoming.Request.InputStream.CopyToAsync(compressed, deadline.Token)
                        use decompressor = new ZstdSharp.Decompressor()
                        let plain = decompressor.Unwrap(ReadOnlySpan<byte>(compressed.ToArray())).ToArray()
                        bodies.Add(Encoding.UTF8.GetString plain)

                        if index = 2 || secondHttpStatus = 401 then
                            incoming.Response.StatusCode <- 401
                            incoming.Response.Close()
                        else
                            let bytes = Encoding.UTF8.GetBytes("data: " + completedEvent + "\n\n")
                            incoming.Response.StatusCode <- 200
                            incoming.Response.ContentType <- "text/event-stream"
                            incoming.Response.ContentLength64 <- int64 bytes.Length
                            do! incoming.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                            incoming.Response.Close()
            }

        let configuration =
            Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture\"}}"
            |> ok
            |> _.model

        let session = SessionId.derive [ "codex-fallback-recovery" ] |> ok
        let frames = ResizeArray<string>()

        let work =
            ProviderHttp.withAuthorizationRecovery
                (source.authorize (SessionId.toText session))
                (fun authorization ->
                    ResponsesTransport.read
                        { configuration with
                            baseUrl = endpoint }
                        session
                        authorization
                        "{\"stream\":true,\"model\":\"fixture\",\"input\":[]}"
                        (fun frame ->
                            frames.Add frame
                            false)
                        deadline.Token)
                deadline.Token

        if secondHttpStatus = 401 then
            Expect.throwsT<ProviderHttp.ProviderUnauthorized>
                (fun () -> work.GetAwaiter().GetResult())
                "the second HTTP rejection ends the request"
        else
            work.GetAwaiter().GetResult()
            Expect.equal frames.Count 1 "HTTP retry completes the generation"

        server.GetAwaiter().GetResult()
        Expect.equal refreshes 1 "fallback recovery refreshes once"
        Expect.equal requests.Count 4 "one allowance covers WebSocket and HTTP fallback"

        Expect.equal
            (requests |> Seq.map fst |> Seq.toList)
            [ "GET"; "POST"; "GET"; "POST" ]
            "each observation uses fallback"

        Expect.equal
            (requests |> Seq.map snd |> Seq.toList)
            [ "Bearer fixture-access"
              "Bearer fixture-access"
              "Bearer fixture-replacement"
              "Bearer fixture-replacement" ]
            "both transports use the same request-scoped bearer"

        Expect.equal bodies.Count 2 "each HTTP request includes a body"
        Expect.equal bodies[0] bodies[1] "recovery resends the same logical request"
    finally
        File.Delete authPath

let tests =
    testList
        "codex transport"
        [ testList
              "unit"
              [ testCase "late old-credential rejections preserve a rejected replacement's refresh fence"
                <| fun () ->
                    for action in [ ProviderHttp.RecordRejection; ProviderHttp.RecoverRejection ] do
                        let mutable refreshes = 0

                        let refresh (current: CodexAuth.Tokens) _ =
                            refreshes <- refreshes + 1

                            Task.FromResult(
                                CodexAuth.Refreshed
                                    { current with
                                        accessToken = "replacement-" + string refreshes
                                        refreshToken = "refresh-" + string refreshes
                                        refreshAfter = Some(DateTimeOffset.UtcNow.AddHours 1.0) }
                            )

                        let path, source = fixtureAuthSource refresh

                        try
                            let authorize session =
                                source.authorize session CancellationToken.None
                                |> fun work -> work.GetAwaiter().GetResult()

                            let reject (authorization: ProviderHttp.RequestAuthorization) action =
                                authorization.onUnauthorized.Value action CancellationToken.None
                                |> fun work -> work.GetAwaiter().GetResult()

                            let primary = authorize "primary"
                            let delayed = authorize "delayed"
                            Expect.isTrue (reject primary ProviderHttp.RecoverRejection) "the original bearer refreshes"

                            let replacement = authorize "primary"

                            Expect.isFalse
                                (reject replacement ProviderHttp.RecordRejection)
                                "a second rejection ends that request"

                            reject delayed action |> ignore

                            let resumed = authorize "delayed"

                            Expect.contains
                                resumed.headers
                                ("Authorization", "Bearer replacement-2")
                                "the known-rejected replacement is refreshed before reuse"

                            Expect.equal refreshes 2 "a stale rejection cannot clear the current refresh fence"
                        finally
                            File.Delete path
                testCase "host provider scope shares credential rotation across response and compaction adapters"
                <| fun () ->
                    let mutable creations = 0
                    let mutable captured = None
                    let mutable refreshes = 0

                    let refresh (current: CodexAuth.Tokens) _ =
                        refreshes <- refreshes + 1

                        Task.FromResult(
                            CodexAuth.Refreshed
                                { current with
                                    accessToken = "shared-replacement"
                                    refreshToken = "shared-refresh"
                                    refreshAfter = Some(DateTimeOffset.UtcNow.AddHours 1.0) }
                        )

                    let path =
                        Path.Combine(
                            Path.GetTempPath(),
                            "galatea-shared-auth-" + Guid.NewGuid().ToString("N") + ".json"
                        )

                    File.WriteAllText(path, auth "fixture-user")

                    try
                        let scope =
                            new ProviderFactory.Scope(fun _ selected originator ->
                                creations <- creations + 1
                                let source = CodexAuth.createSourceWith refresh selected originator
                                captured <- source
                                source)

                        let config =
                            Config.parse """{"model":{"kind":"openai-chatgpt","model":"fixture"}}"""
                            |> ok
                            |> _.model

                        let config = { config with authFile = Some path }

                        let limits =
                            { maxParts = 32
                              maxInlineUtf8Bytes = 16384L
                              maxReferencedBytes = 65536L
                              maxPreviewUtf8Bytes = 1024L }

                        let noMedia (_: SessionId) (_: ExactContentRef) : Result<byte[], string> = Error "No media"

                        scope.Family limits noMedia config |> ignore

                        scope.Create
                            limits
                            noMedia
                            { config with
                                model = "compaction-model" }
                        |> ignore

                        Expect.equal creations 1 "both adapters hold the same source and refresh lock"

                        let shared = captured |> Option.get

                        let authorization =
                            shared.authorize "response" CancellationToken.None
                            |> fun work -> work.GetAwaiter().GetResult()

                        let recovered =
                            authorization.onUnauthorized.Value ProviderHttp.RecoverRejection CancellationToken.None
                            |> fun work -> work.GetAwaiter().GetResult()

                        Expect.isTrue recovered "the rejected response credential refreshes"

                        let authorization =
                            captured.Value.authorize "compaction" CancellationToken.None
                            |> fun work -> work.GetAwaiter().GetResult()

                        Expect.contains
                            authorization.headers
                            ("Authorization", "Bearer shared-replacement")
                            "compaction uses the rotated bearer"

                        Expect.contains
                            authorization.headers
                            ("session-id", "compaction")
                            "sharing credentials preserves conversation identity"

                        Expect.equal refreshes 1 "compaction does not refresh the old credential again"

                        let independent =
                            new ProviderFactory.Scope(fun _ selected originator ->
                                creations <- creations + 1
                                CodexAuth.createSourceWith refresh selected originator)

                        independent.Create limits noMedia config |> ignore
                        Expect.equal creations 2 "a new host owns its own credential source"
                    finally
                        File.Delete path
                testCase "credential binding stays pinned when the selected file changes"
                <| fun () ->
                    let path =
                        Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N") + ".json")

                    try
                        File.WriteAllText(path, auth "first")

                        let source =
                            CodexAuth.createSourceWith
                                (fun _ _ -> failtest "Fresh fixture credentials must not refresh")
                                path
                                "fixture"
                            |> Option.get

                        let authorization =
                            source.authorize "session-fixture" CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        Expect.isTrue
                            (authorization.headers |> List.exists (fun (key, _) -> key = "Authorization"))
                            "selected credential authorizes the request"

                        File.WriteAllText(path, (auth "another").Replace("fixture-access", "other-access"))

                        let next =
                            source.authorize "session-fixture" CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        Expect.equal
                            next.headers
                            authorization.headers
                            "changed files do not silently replace the process-bound principal"
                    finally
                        if File.Exists path then
                            File.Delete path
                testCase "refresh failure and caller cancellation do not resend a rejected request"
                <| fun () ->
                    let mutable refreshes = 0

                    let refresh _ _ =
                        refreshes <- refreshes + 1
                        Task.FromResult(CodexAuth.TransientFailure "fixture offline")

                    let authPath, source = fixtureAuthSource refresh

                    try
                        let mutable sends = 0

                        let rejected =
                            ProviderHttp.withAuthorizationRecovery
                                (source.authorize "fixture-session")
                                (fun _ ->
                                    task {
                                        sends <- sends + 1
                                        return raise (ProviderHttp.ProviderUnauthorized "fixture 401")
                                    })
                                CancellationToken.None

                        Expect.throwsT<ProviderHttp.ProviderUnauthorized>
                            (fun () -> rejected.GetAwaiter().GetResult())
                            "failed refresh preserves the rejection"

                        Expect.equal sends 1 "failed refresh does not resend"
                        Expect.equal refreshes 1 "failed refresh is observationed once"
                    finally
                        File.Delete authPath

                    use cancellation = new CancellationTokenSource()
                    let mutable cancelledSends = 0
                    let mutable cancelledRefreshes = 0

                    let rotatingRefresh (current: CodexAuth.Tokens) _ =
                        cancelledRefreshes <- cancelledRefreshes + 1
                        cancellation.Cancel()

                        Task.FromResult(
                            CodexAuth.Refreshed
                                { current with
                                    accessToken = "fixture-replacement"
                                    refreshToken = "fixture-rotated"
                                    refreshAfter = Some(DateTimeOffset.UtcNow.AddHours 1.0) }
                        )

                    let cancellingAuthPath, cancellingSource = fixtureAuthSource rotatingRefresh

                    try
                        let cancelled =
                            ProviderHttp.withAuthorizationRecovery
                                (cancellingSource.authorize "fixture-session")
                                (fun _ ->
                                    task {
                                        cancelledSends <- cancelledSends + 1
                                        return raise (ProviderHttp.ProviderUnauthorized "fixture 401")
                                    })
                                cancellation.Token

                        Expect.throwsT<OperationCanceledException>
                            (fun () -> cancelled.GetAwaiter().GetResult())
                            "cancellation during credential rotation stops the resend"

                        Expect.equal cancelledSends 1 "cancelled request is not resent"
                        Expect.equal cancelledRefreshes 1 "started refresh completes once"
                        use persisted = JsonDocument.Parse(File.ReadAllText cancellingAuthPath)
                        let tokens = persisted.RootElement.GetProperty("tokens")

                        Expect.equal
                            (tokens.GetProperty("refresh_token").GetString())
                            "fixture-rotated"
                            "cancellation does not discard a rotated refresh token"
                    finally
                        File.Delete cancellingAuthPath ]
          testList
              "integration"
              [ testCase "Codex handshake HTTP refusals and Retry-After use the HTTP outcome contract"
                <| fun () ->
                    let config =
                        Config.parse """{"model":{"kind":"openai-chatgpt","model":"fixture"}}"""
                        |> ok
                        |> _.model

                    let limits =
                        { maxParts = 8
                          maxInlineUtf8Bytes = 16384L
                          maxReferencedBytes = 65536L
                          maxPreviewUtf8Bytes = 1024L }

                    let session = SessionId.derive [ "codex-handshake-outcomes" ] |> ok

                    let authorization: ProviderHttp.RequestAuthorization =
                        { headers = []; onUnauthorized = None }

                    for status in [ 400; 403; 413; 408; 425; 429; 500; 503 ] do
                        let listener, endpoint = fixtureListener ()
                        use listener = listener
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                        let server =
                            task {
                                let! incoming = listener.GetContextAsync().WaitAsync deadline.Token
                                incoming.Response.StatusCode <- status
                                incoming.Response.Headers["Retry-After"] <- "2"
                                incoming.Response.Close()
                            }


                        let pending =
                            ProviderHttp.captureOutcome limits deadline.Token (fun () ->
                                task {
                                    do!
                                        ResponsesTransport.read
                                            { config with baseUrl = endpoint }
                                            session
                                            authorization
                                            "{}"
                                            (fun _ -> false)
                                            deadline.Token

                                    return
                                        { items = []
                                          envelope = None
                                          visibleReasoning = None
                                          stopReason = StopReason.Natural
                                          usage = ModelUsage.unknown }
                                })

                        let outcome = pending.GetAwaiter().GetResult()
                        server.GetAwaiter().GetResult()

                        match status, outcome with
                        | (400 | 403), CallOutcome.Refused problem ->
                            Expect.equal
                                problem.kind
                                ProblemKind.General
                                "definitive refusal is not uncertain transport"
                        | 413, CallOutcome.Refused problem ->
                            Expect.equal problem.kind ProblemKind.TooLarge "handshake size rejection is typed"
                        | (408 | 425 | 429 | 500 | 503), CallOutcome.Refused problem ->
                            Expect.stringContains
                                (Content.preview problem.detail)
                                "Suggested retry delay: 2 seconds."
                                "handshake preserves Retry-After without scheduling work"
                        | _, other -> failtestf "Handshake HTTP %d returned %A" status other
                testCase "Codex sends one response.create and reads bounded native frames"
                <| fun () ->
                    use port = new TcpListener(IPAddress.Loopback, 0)
                    port.Start()
                    let number = (port.LocalEndpoint :?> IPEndPoint).Port
                    port.Stop()
                    use listener = new HttpListener()
                    let endpoint = $"http://127.0.0.1:{number}"
                    listener.Prefixes.Add(endpoint + "/")
                    listener.Start()
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                    let server =
                        task {
                            let! request = listener.GetContextAsync().WaitAsync deadline.Token

                            Expect.equal
                                request.Request.Headers["OpenAI-Beta"]
                                "responses_websockets=2026-02-06"
                                "negotiated Responses WebSocket protocol"

                            let! accepted = request.AcceptWebSocketAsync(null)
                            use socket = accepted.WebSocket
                            let buffer = Array.zeroCreate<byte> 4096
                            let! frame = socket.ReceiveAsync(buffer.AsMemory(), deadline.Token)
                            let received = Encoding.UTF8.GetString(buffer, 0, frame.Count)
                            use body = JsonDocument.Parse received

                            Expect.equal
                                (body.RootElement.GetProperty("type").GetString())
                                "response.create"
                                "one generation frame is sent"

                            Expect.isTrue
                                (body.RootElement.GetProperty("stream").GetBoolean())
                                "WebSocket preserves the Responses streaming contract"

                            let bytes =
                                Encoding.UTF8.GetBytes
                                    "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}"

                            do! socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, deadline.Token)
                        }

                    let configuration =
                        Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture\"}}"
                        |> ok
                        |> _.model

                    let authorization: ProviderHttp.RequestAuthorization =
                        { headers = [ "Authorization", "Bearer fixture" ]
                          onUnauthorized = None }

                    let frames = ResizeArray<string>()

                    ResponsesTransport.read
                        { configuration with
                            baseUrl = endpoint }
                        (SessionId.derive [ "codex-transport" ] |> ok)
                        authorization
                        "{\"stream\":true,\"model\":\"fixture\",\"input\":[]}"
                        (fun value ->
                            frames.Add value
                            false)
                        deadline.Token
                    |> fun task -> task.GetAwaiter().GetResult()

                    server.GetAwaiter().GetResult()
                    Expect.equal frames.Count 1 "terminal native frame is delivered once"
                testCase "Lite WebSocket uses each durable session across adapter recreation"
                <| fun () ->
                    let authPath =
                        Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N") + ".json")

                    File.WriteAllText(authPath, auth "fixture-user")

                    try
                        use port = new TcpListener(IPAddress.Loopback, 0)
                        port.Start()
                        let number = (port.LocalEndpoint :?> IPEndPoint).Port
                        port.Stop()
                        use listener = new HttpListener()
                        let endpoint = $"http://127.0.0.1:{number}"
                        listener.Prefixes.Add(endpoint + "/")
                        listener.Start()
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                        let received = ResizeArray<string * string * string * string>()

                        let server =
                            task {
                                for _ in 1..3 do
                                    let! incoming = listener.GetContextAsync().WaitAsync deadline.Token

                                    let header (name: string) =
                                        incoming.Request.Headers[name] |> Option.ofObj |> Option.defaultValue ""

                                    let sessionHeader = header "session-id"
                                    let threadHeader = header "thread-id"
                                    let requestHeader = header "x-client-request-id"
                                    let! accepted = incoming.AcceptWebSocketAsync(null)
                                    use socket = accepted.WebSocket
                                    let buffer = Array.zeroCreate<byte> 8192
                                    let! frame = socket.ReceiveAsync(buffer.AsMemory(), deadline.Token)

                                    received.Add(
                                        sessionHeader,
                                        threadHeader,
                                        requestHeader,
                                        Encoding.UTF8.GetString(buffer, 0, frame.Count)
                                    )

                                    let bytes =
                                        Encoding.UTF8.GetBytes
                                            """{"type":"response.completed","response":{"status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1}}}"""

                                    do!
                                        socket.SendAsync(
                                            bytes.AsMemory(),
                                            WebSocketMessageType.Text,
                                            true,
                                            deadline.Token
                                        )
                            }

                        let configuration =
                            Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture-model\"}}"
                            |> ok
                            |> _.model

                        let config =
                            { configuration with
                                baseUrl = endpoint
                                authFile = Some authPath }

                        let limits =
                            { maxParts = 8
                              maxInlineUtf8Bytes = 16_384L
                              maxReferencedBytes = 65_536L
                              maxPreviewUtf8Bytes = 1024L }

                        let content value = Content.text limits value |> ok
                        let sessionA = SessionId.derive [ "codex-lite-a" ] |> ok
                        let sessionB = SessionId.derive [ "codex-lite-b" ] |> ok

                        let binding =
                            { model = "fixture-model"
                              dialect = "responses"
                              reasoningEffort = None
                              workingDirectory = "/tmp"
                              tools = Set.empty
                              readScope = []
                              writeScope = [] }

                        let source = InputSource.User

                        let resolve (_: SessionId) (_: ExactContentRef) : Result<byte[], string> =
                            Error "No media in this fixture."

                        let run model session =
                            let request =
                                { session = session
                                  binding = binding
                                  prefix = content "instructions"
                                  purpose = ModelPurpose.Respond
                                  prefixDigest = "stable-prefix"
                                  tools = []
                                  conversation = [ TranscriptItem.Input(source, content "hello") ]
                                  envelopes = []
                                  inputs = [] }

                            let observation =
                                { session = session
                                  binding = binding
                                  callId = CallId.derive [ "codex-lite"; SessionId.toText session ] |> ok
                                  executionId = CallId.derive [ "codex-lite"; SessionId.toText session ] |> ok


                                  deadline = Instant Int64.MaxValue
                                  stream = ignore
                                  observeUsage = ignore }

                            match
                                model.turn observation request deadline.Token
                                |> fun work -> work.GetAwaiter().GetResult()
                            with
                            | CallOutcome.Returned _ -> ()
                            | other -> failtestf "Unexpected Codex Lite outcome %A" other

                        let initial = ProviderFactory.create limits resolve config
                        run initial sessionA
                        run initial sessionB
                        let reopened = ProviderFactory.create limits resolve config
                        run reopened sessionA
                        server.GetAwaiter().GetResult()

                        let expected =
                            [ SessionId.toText sessionA
                              SessionId.toText sessionB
                              SessionId.toText sessionA ]

                        for index in 0..2 do
                            let sessionHeader, threadHeader, requestHeader, payload = received[index]
                            Expect.equal sessionHeader expected[index] "session header follows the durable request"
                            Expect.equal threadHeader expected[index] "thread header follows the durable request"
                            Expect.equal requestHeader expected[index] "request header follows the durable request"
                            use wire = JsonDocument.Parse payload
                            let metadata = wire.RootElement.GetProperty("client_metadata")

                            Expect.equal
                                (metadata.GetProperty("session_id").GetString())
                                expected[index]
                                "WebSocket session metadata"

                            Expect.equal
                                (metadata.GetProperty("thread_id").GetString())
                                expected[index]
                                "WebSocket thread metadata"

                            Expect.equal
                                (metadata
                                    .GetProperty("ws_request_header_x_openai_internal_codex_responses_lite")
                                    .GetString())
                                "true"
                                "Lite marker belongs to the response.create frame"

                        Expect.notEqual expected[0] expected[1] "distinct sessions keep distinct transport identities"
                    finally
                        File.Delete authPath
                testCase "Codex host scope reuses a connection and sends only new inputs after native output"
                <| fun () ->
                    let authPath =
                        Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N") + ".json")

                    File.WriteAllText(authPath, auth "fixture-user")

                    try
                        use port = new TcpListener(IPAddress.Loopback, 0)
                        port.Start()
                        let number = (port.LocalEndpoint :?> IPEndPoint).Port
                        port.Stop()
                        use listener = new HttpListener()
                        let endpoint = $"http://127.0.0.1:{number}"
                        listener.Prefixes.Add(endpoint + "/")
                        listener.Start()
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                        let received = ResizeArray<string>()

                        let response =
                            """{"type":"response.completed","response":{"id":"resp_first","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"cipher","summary":[]},{"type":"function_call","id":"f1","call_id":"native-call","name":"sum","arguments":"{\"value\":1}","status":"completed"}],"usage":{"input_tokens":7,"output_tokens":3}}}"""

                        let server =
                            task {
                                let! incoming = listener.GetContextAsync().WaitAsync deadline.Token
                                let! accepted = incoming.AcceptWebSocketAsync(null)
                                use socket = accepted.WebSocket

                                for index in 0..2 do
                                    let buffer = Array.zeroCreate<byte> 8192
                                    let! frame = socket.ReceiveAsync(buffer.AsMemory(), deadline.Token)
                                    received.Add(Encoding.UTF8.GetString(buffer, 0, frame.Count))
                                    use wire = JsonDocument.Parse(received[index])

                                    let route =
                                        JsonValue.optionalString
                                            (wire.RootElement.GetProperty "client_metadata")
                                            "x-codex-turn-state"

                                    Expect.equal
                                        route
                                        (if index = 1 then Some "sticky-route" else None)
                                        "routing follows execution identity across model calls"

                                    do!
                                        socket.SendAsync(
                                            (Utf8.encode
                                                """{"type":"response.metadata","headers":{"x-codex-turn-state":"sticky-route"}}""")
                                                .AsMemory(),
                                            WebSocketMessageType.Text,
                                            true,
                                            deadline.Token
                                        )

                                    let responseNode = System.Text.Json.Nodes.JsonNode.Parse(response) |> nonNull
                                    let result = responseNode["response"] |> nonNull
                                    let output = (result["output"] |> nonNull).AsArray()

                                    for index in 0 .. output.Count - 1 do
                                        let doneEvent =
                                            "{\"type\":\"response.output_item.done\",\"output_index\":"
                                            + string index
                                            + ",\"item\":"
                                            + (output[index] |> nonNull).ToJsonString()
                                            + "}"

                                        do!
                                            socket.SendAsync(
                                                (Encoding.UTF8.GetBytes doneEvent).AsMemory(),
                                                WebSocketMessageType.Text,
                                                true,
                                                deadline.Token
                                            )

                                    result.AsObject().Remove("output") |> ignore
                                    let bytes = Encoding.UTF8.GetBytes(responseNode.ToJsonString())

                                    do!
                                        socket.SendAsync(
                                            bytes.AsMemory(),
                                            WebSocketMessageType.Text,
                                            true,
                                            deadline.Token
                                        )
                            }

                        let configuration =
                            Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture-model\"}}"
                            |> ok
                            |> _.model

                        let config =
                            { configuration with
                                baseUrl = endpoint
                                authFile = Some authPath }

                        let limits =
                            { maxParts = 8
                              maxInlineUtf8Bytes = 16_384L
                              maxReferencedBytes = 65_536L
                              maxPreviewUtf8Bytes = 1024L }

                        let content value = Content.text limits value |> ok
                        let session = SessionId.derive [ "codex-conformance" ] |> ok

                        let source = InputSource.User

                        let declaration =
                            ToolContracts.declaration
                                "sum"
                                "Add numbers"
                                "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"},\"note\":{\"type\":\"string\"}},\"required\":[\"value\"]}"

                        let first =
                            { session = session
                              binding =
                                { model = "fixture-model"
                                  dialect = "responses"
                                  reasoningEffort = None
                                  workingDirectory = "/tmp"
                                  tools = set [ "sum" ]
                                  readScope = []
                                  writeScope = [] }
                              prefix = content "instructions"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "stable-prefix"
                              tools = [ declaration ]
                              conversation = [ TranscriptItem.Input(source, content "calculate") ]
                              envelopes = []
                              inputs = [] }

                        let observation =
                            { session = session
                              binding = first.binding
                              callId = CallId.derive [ "codex" ] |> ok
                              executionId = CallId.derive [ "codex" ] |> ok


                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let resolve (_: SessionId) (_: ExactContentRef) : Result<byte[], string> =
                            Error "No media in this fixture."

                        use providers = new ProviderFactory.Scope()
                        let family = providers.Family limits resolve config

                        let result execution (turn: TurnRequest) =
                            let observation =
                                { observation with
                                    callId = CallId.derive [ Guid.NewGuid().ToString() ] |> ok
                                    executionId = CallId.derive [ execution ] |> ok }

                            match
                                (family turn.binding).turn observation turn deadline.Token
                                |> fun work -> work.GetAwaiter().GetResult()
                            with
                            | CallOutcome.Returned value -> value
                            | other -> failtestf "Unexpected Codex outcome %A" other

                        let firstResponse = result "first-execution" first

                        let following =
                            { first with
                                conversation =
                                    first.conversation
                                    @ (Admission.items limits first.tools firstResponse |> Transcript.response)
                                    @ [ TranscriptItem.ToolResult("native-call", content "one")
                                        TranscriptItem.Input(source, content "continue") ]
                                envelopes = firstResponse.envelope |> Option.toList }

                        result "first-execution" following |> ignore
                        result "next-execution" following |> ignore
                        server.GetAwaiter().GetResult()
                        Expect.equal received.Count 3 "three calls reuse one socket across two executions"
                        use second = JsonDocument.Parse received[1]
                        let wire = second.RootElement

                        let input = wire.GetProperty("input").EnumerateArray() |> Seq.toArray

                        Expect.equal
                            (wire.GetProperty("previous_response_id").GetString())
                            "resp_first"
                            "confirmed response is the baseline"

                        Expect.equal input.Length 2 "reasoning and calls already on the socket are not resent"

                        Expect.equal
                            (input[0].GetProperty("call_id").GetString())
                            "native-call"
                            "new result matches the retained call"

                        Expect.equal
                            (input[1].GetProperty("role").GetString())
                            "user"
                            "new user input follows the result"
                    finally
                        File.Delete authPath
                testCase "Codex falls back to HTTP SSE with retained native pairs after compaction"
                <| fun () ->
                    let authPath =
                        Path.Combine(Path.GetTempPath(), "galatea-auth-" + Guid.NewGuid().ToString("N") + ".json")

                    File.WriteAllText(authPath, auth "fixture-user")

                    try
                        use port = new TcpListener(IPAddress.Loopback, 0)
                        port.Start()
                        let number = (port.LocalEndpoint :?> IPEndPoint).Port
                        port.Stop()
                        use listener = new HttpListener()
                        let endpoint = $"http://127.0.0.1:{number}"
                        listener.Prefixes.Add(endpoint + "/")
                        listener.Start()
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)

                        let server =
                            task {
                                let! upgrade = listener.GetContextAsync().WaitAsync deadline.Token

                                Expect.equal
                                    (upgrade.Request.RawUrl |> Option.ofObj |> Option.defaultValue "")
                                    "/responses"
                                    "WebSocket endpoint"

                                upgrade.Response.StatusCode <- 426
                                upgrade.Response.Close()

                                let! fallback = listener.GetContextAsync().WaitAsync deadline.Token
                                Expect.equal fallback.Request.HttpMethod "POST" "fallback uses HTTP POST"

                                Expect.equal
                                    (fallback.Request.Headers["Content-Encoding"]
                                     |> Option.ofObj
                                     |> Option.defaultValue "")
                                    "zstd"
                                    "Codex fallback compresses the request"

                                use compressed = new MemoryStream()
                                do! fallback.Request.InputStream.CopyToAsync(compressed, deadline.Token)
                                use decompressor = new ZstdSharp.Decompressor()

                                let decompressed =
                                    decompressor.Unwrap(ReadOnlySpan<byte>(compressed.ToArray())).ToArray()

                                let sent = Encoding.UTF8.GetString decompressed

                                let event =
                                    """data: {"type":"response.completed","response":{"status":"completed","output":[],"usage":{"input_tokens":9,"output_tokens":2}}}"""
                                    + "\n\n"

                                let bytes = Encoding.UTF8.GetBytes event
                                fallback.Response.StatusCode <- 200
                                fallback.Response.ContentType <- "text/event-stream"
                                fallback.Response.ContentLength64 <- int64 bytes.Length
                                do! fallback.Response.OutputStream.WriteAsync(bytes.AsMemory(), deadline.Token)
                                fallback.Response.Close()
                                return sent
                            }

                        let configuration =
                            Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture-model\"}}"
                            |> ok
                            |> _.model

                        let config =
                            { configuration with
                                baseUrl = endpoint
                                authFile = Some authPath }

                        let limits =
                            { maxParts = 8
                              maxInlineUtf8Bytes = 16_384L
                              maxReferencedBytes = 65_536L
                              maxPreviewUtf8Bytes = 1024L }

                        let content value = Content.text limits value |> ok
                        let session = SessionId.derive [ "codex-fallback" ] |> ok

                        let source = InputSource.User

                        let call =
                            { providerCallId = "native-call"
                              name = "sum"
                              arguments = ExactText.tryCreate 128L "{\"value\":1}" |> ok }

                        let declaration =
                            ToolContracts.declaration
                                "sum"
                                "Add numbers"
                                "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"}},\"required\":[\"value\"]}"

                        let turn =
                            { session = session
                              binding =
                                { model = "fixture-model"
                                  dialect = "responses"
                                  reasoningEffort = None
                                  workingDirectory = "/tmp"
                                  tools = set [ "sum" ]
                                  readScope = []
                                  writeScope = [] }
                              prefix = content "instructions"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "stable-prefix"
                              tools = [ declaration ]
                              conversation =
                                [ TranscriptItem.Input(source, content "summary of earlier work")
                                  TranscriptItem.ToolCall call
                                  TranscriptItem.ToolResult("native-call", content "one")
                                  TranscriptItem.Input(source, content "new work") ]
                              envelopes = []
                              inputs = [] }

                        let observation =
                            { session = session
                              binding = turn.binding
                              callId = CallId.derive [ "codex-fallback" ] |> ok
                              executionId = CallId.derive [ "codex-fallback" ] |> ok


                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let resolve (_: SessionId) (_: ExactContentRef) : Result<byte[], string> =
                            Error "No media in this fixture."

                        let model = ProviderFactory.create limits resolve config

                        match
                            model.turn observation turn deadline.Token
                            |> fun work -> work.GetAwaiter().GetResult()
                        with
                        | CallOutcome.Returned response ->
                            Expect.equal response.usage.inputTokens (Some 9L) "fallback usage reaches adapter"
                        | other -> failtestf "Unexpected Codex fallback outcome %A" other

                        let sent = server.GetAwaiter().GetResult()
                        use wire = JsonDocument.Parse sent

                        // Lite prepends the tool declaration and developer instructions.
                        let input =
                            wire.RootElement.GetProperty("input").EnumerateArray()
                            |> Seq.skip 2
                            |> Seq.toArray

                        Expect.equal (input[0].GetProperty("role").GetString()) "user" "summary is first"

                        Expect.equal
                            (input[1].GetProperty("type").GetString())
                            "function_call"
                            "retained call stays native"

                        Expect.equal
                            (input[2].GetProperty("type").GetString())
                            "function_call_output"
                            "result follows call"

                        Expect.equal (input[1].GetProperty("call_id").GetString()) "native-call" "retained identity"
                        Expect.equal (input[2].GetProperty("call_id").GetString()) "native-call" "result identity"
                        Expect.equal (input[3].GetProperty("role").GetString()) "user" "new input follows result"
                    finally
                        File.Delete authPath
                testCase "WebSocket 401 refreshes once and completes the same Lite request"
                <| fun () ->
                    let listener, endpoint = fixtureListener ()
                    use listener = listener
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                    let received = ResizeArray<string * string * string * string * string>()
                    let mutable refreshes = 0

                    let refresh (current: CodexAuth.Tokens) _ =
                        refreshes <- refreshes + 1

                        Task.FromResult(
                            CodexAuth.Refreshed
                                { current with
                                    accessToken = "fixture-replacement"
                                    refreshToken = "fixture-rotated"
                                    refreshAfter = Some(DateTimeOffset.UtcNow.AddHours 1.0) }
                        )

                    let authPath, source = fixtureAuthSource refresh

                    try
                        let server =
                            task {
                                for observation in 1..2 do
                                    let! incoming = listener.GetContextAsync().WaitAsync deadline.Token

                                    let header (name: string) =
                                        incoming.Request.Headers[name] |> Option.ofObj |> Option.defaultValue ""

                                    received.Add(
                                        header "Authorization",
                                        header "session-id",
                                        header "thread-id",
                                        header "x-client-request-id",
                                        header "x-openai-internal-codex-responses-lite"
                                    )

                                    if observation = 1 then
                                        incoming.Response.StatusCode <- 401
                                        incoming.Response.Close()
                                    else
                                        let! accepted = incoming.AcceptWebSocketAsync(null)
                                        use socket = accepted.WebSocket
                                        let buffer = Array.zeroCreate<byte> 8192
                                        let! frame = socket.ReceiveAsync(buffer.AsMemory(), deadline.Token)
                                        let payload = Encoding.UTF8.GetString(buffer, 0, frame.Count)
                                        use wire = JsonDocument.Parse payload

                                        Expect.equal
                                            (wire.RootElement.GetProperty("type").GetString())
                                            "response.create"
                                            "the recovered request sends its generation frame"

                                        let metadata = wire.RootElement.GetProperty("client_metadata")

                                        Expect.equal
                                            (metadata
                                                .GetProperty("ws_request_header_x_openai_internal_codex_responses_lite")
                                                .GetString())
                                            "true"
                                            "the Lite frame marker survives recovery"

                                        let bytes = Encoding.UTF8.GetBytes completedEvent

                                        do!
                                            socket.SendAsync(
                                                bytes.AsMemory(),
                                                WebSocketMessageType.Text,
                                                true,
                                                deadline.Token
                                            )
                            }

                        let configuration =
                            Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture\"}}"
                            |> ok
                            |> _.model

                        let session = SessionId.derive [ "codex-ws-recovery" ] |> ok
                        let sessionId = SessionId.toText session

                        let authorize cancellation =
                            task {
                                let! authorization = source.authorize sessionId cancellation

                                return
                                    { authorization with
                                        headers =
                                            ("x-openai-internal-codex-responses-lite", "true") :: authorization.headers }
                            }

                        let frames = ResizeArray<string>()

                        ProviderHttp.withAuthorizationRecovery
                            authorize
                            (fun authorization ->
                                ResponsesTransport.read
                                    { configuration with
                                        baseUrl = endpoint }
                                    session
                                    authorization
                                    "{\"stream\":true,\"model\":\"fixture\",\"input\":[]}"
                                    (fun frame ->
                                        frames.Add frame
                                        false)
                                    deadline.Token)
                            deadline.Token
                        |> fun work -> work.GetAwaiter().GetResult()

                        server.GetAwaiter().GetResult()
                        Expect.equal refreshes 1 "one rejected bearer causes one refresh"
                        Expect.equal received.Count 2 "the same request is resent once"
                        Expect.equal frames.Count 1 "recovered generation completes"

                        let firstBearer, _, _, _, _ = received[0]

                        let secondBearer, sessionHeader, threadHeader, requestHeader, liteHeader =
                            received[1]

                        Expect.equal firstBearer "Bearer fixture-access" "the first handshake uses the original bearer"
                        Expect.equal secondBearer "Bearer fixture-replacement" "the retry uses the refreshed bearer"
                        Expect.equal sessionHeader sessionId "session identity survives recovery"
                        Expect.equal threadHeader sessionId "thread identity survives recovery"
                        Expect.equal requestHeader sessionId "request identity survives recovery"
                        Expect.equal liteHeader "true" "Lite header survives recovery"
                        use persisted = JsonDocument.Parse(File.ReadAllText authPath)
                        let persistedTokens = persisted.RootElement.GetProperty("tokens")

                        Expect.equal
                            (persistedTokens.GetProperty("access_token").GetString())
                            "fixture-replacement"
                            "rotated access token is durable"

                        Expect.equal
                            (persistedTokens.GetProperty("refresh_token").GetString())
                            "fixture-rotated"
                            "rotated refresh token is durable"
                    finally
                        File.Delete authPath
                testCase "a second WebSocket 401 stops after one refresh"
                <| fun () ->
                    let listener, endpoint = fixtureListener ()
                    use listener = listener
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                    let bearers = ResizeArray<string>()
                    let mutable refreshes = 0

                    let refresh (current: CodexAuth.Tokens) _ =
                        refreshes <- refreshes + 1

                        Task.FromResult(
                            CodexAuth.Refreshed
                                { current with
                                    accessToken = "fixture-replacement"
                                    refreshToken = "fixture-rotated"
                                    refreshAfter = Some(DateTimeOffset.UtcNow.AddHours 1.0) }
                        )

                    let authPath, source = fixtureAuthSource refresh

                    try
                        let server =
                            task {
                                for _ in 1..2 do
                                    let! incoming = listener.GetContextAsync().WaitAsync deadline.Token

                                    bearers.Add(
                                        incoming.Request.Headers["Authorization"]
                                        |> Option.ofObj
                                        |> Option.defaultValue ""
                                    )

                                    incoming.Response.StatusCode <- 401
                                    incoming.Response.Close()
                            }

                        let configuration =
                            Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture\"}}"
                            |> ok
                            |> _.model

                        let session = SessionId.derive [ "codex-ws-double-401" ] |> ok

                        let work =
                            ProviderHttp.withAuthorizationRecovery
                                (source.authorize (SessionId.toText session))
                                (fun authorization ->
                                    ResponsesTransport.read
                                        { configuration with
                                            baseUrl = endpoint }
                                        session
                                        authorization
                                        "{\"stream\":true,\"model\":\"fixture\",\"input\":[]}"
                                        (fun _ -> false)
                                        deadline.Token)
                                deadline.Token

                        Expect.throwsT<ProviderHttp.ProviderUnauthorized>
                            (fun () -> work.GetAwaiter().GetResult())
                            "a second rejected bearer is final for this request"

                        server.GetAwaiter().GetResult()
                        Expect.equal bearers.Count 2 "there is no third handshake"
                        Expect.equal bearers[0] "Bearer fixture-access" "first request bearer"
                        Expect.equal bearers[1] "Bearer fixture-replacement" "replacement request bearer"
                        Expect.equal refreshes 1 "the replacement bearer is not refreshed again"
                    finally
                        File.Delete authPath
                testCase "HTTP fallback 401 refreshes and completes the same request"
                <| fun () -> fallbackRecovery 200
                testCase "a second HTTP fallback 401 does not trigger another refresh"
                <| fun () -> fallbackRecovery 401 ] ]
