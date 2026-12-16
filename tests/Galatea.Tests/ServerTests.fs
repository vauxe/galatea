module Galatea.Tests.ServerTests

open System
open System.Collections.Generic
open System.IO
open System.IO.Pipelines
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Galatea
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Server
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture

let ct = CancellationToken.None
let private runId = Guid.Empty.ToString "N"

let private runResult id outcome =
    {
        runId = id
        outcome = outcome
        spentTokens = 0L
    }

let limit = TimeSpan.FromSeconds 10.

let config url =
    let text =
        $"""{{"providers":[{{"kind":"openai","name":"local","baseUrl":"{url}","apiKey":"placeholder"}}],
                     "models":[{{"name":"primary","provider":"local","model":"main"}}],"autonomy":"ask"}}"""

    Config.parseConfig (bytes text) |> ok

let create cwd : SessionCreate =
    {
        cwd = cwd
        title = "server"
        model = Some "primary"
        autonomy = Some Autonomy.Ask
        readOnly = false
        addDirs = []
        worktree = false
        template = None
        env = Map.empty
    }

let private event name write =
    $"event: {name}\ndata: {Encoding.UTF8.GetString(writeBytes write)}\n\n"

let private finish =
    event "response.completed" (fun w -> fields w "response" ignore)

let answer text =
    event "response.output_text.delta" (fun w -> str w "delta" text) + finish

let calls actions =
    actions
    |> List.mapi (fun i (name, args) ->
        event "response.output_item.done" (fun w ->
            fields w "item" (fun w ->
                str w "type" "function_call"
                str w "call_id" $"call_{i}"
                str w "name" name
                str w "arguments" args)))
    |> String.concat ""
    |> fun text -> text + finish

let shell = "shell", """{"op":"exec","cmd":"echo approved"}"""

let exchange listener response =
    task {
        let! req = accept listener
        let! body = readBody req
        reply req 200 "text/event-stream" response
        return body
    }

let idle (client: EngineClient) id =
    task {
        let poll token =
            task {
                let! h = client.getHistory id 0L token
                return h.status = SessionStatus.Idle
            }

        do! TestSupport.waitUntil limit poll "session did not settle"
        return! client.getHistory id 0L ct
    }

let private command (client: EngineClient) id cmd =
    task {
        let! reply = client.sendCommand id cmd ct

        if cmd.IsUserInput || cmd.IsPrint then
            Expect.isTrue reply.IsStarted "command started"
        else
            Expect.equal reply CommandReply.Accepted "command accepted"
    }

let private read (stream: IAsyncEnumerator<ServerEvent>) =
    task {
        let! more = stream.MoveNextAsync().AsTask().WaitAsync limit
        Expect.isTrue more "stream ended early"
        return stream.Current
    }

let private snapshot stream =
    task {
        let! current = read stream

        match current with
        | ServerEvent.Snapshot h -> return h
        | ServerEvent.Delta _
        | ServerEvent.ToolEvent _
        | ServerEvent.EntryCommitted _
        | ServerEvent.ApprovalRequired _
        | ServerEvent.ApprovalResolved _
        | ServerEvent.StatusChanged _
        | ServerEvent.Completed _
        | ServerEvent.MetadataChanged _
        | ServerEvent.ChildStarted _
        | ServerEvent.ChildStopped _
        | ServerEvent.ProcStarted _
        | ServerEvent.ProcStopped _
        | ServerEvent.QuestionRequired _
        | ServerEvent.QuestionResolved _
        | ServerEvent.Error _ -> return failtest "Expected snapshot first."
    }

let private hosted name tcp run =
    testCaseTask name
    <| fun () ->
        task {
            use tmp = new TempDir()
            let listener, url = LoopbackHttp.listenHttp ()
            use provider = listener
            let home = tmp.Dir "home"
            use engine = new SessionEngine(home, config url)

            let endpoint =
                if tcp then
                    Some(IPEndPoint(IPAddress.Loopback, 0))
                else
                    None

            use! host = Host.StartAsync(home, engine, ?listenTcp = endpoint, binaryHash = "old")
            use connection = Client.connectUnix home
            let work: Task<unit> = run tmp provider host connection.engine
            do! work.WaitAsync(TimeSpan.FromSeconds 25.)
        }

let private transport =
    testList
        "integration.server"
        [
            testCaseTask "Kestrel configures a bounded connection pool for both HTTP listeners"
            <| fun () ->
                task {
                    use socket =
                        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                    let app, _ = Listener.build socket (Some(IPEndPoint(IPAddress.Loopback, 0)))
                    use _app = app :> IAsyncDisposable

                    let options =
                        app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value

                    Expect.equal options.Limits.MaxConcurrentConnections (Nullable 8192L) "connection ceiling"

                    Expect.equal
                        options.Limits.MaxRequestBodySize
                        (Nullable(int64 Api.jsonLimit))
                        "request limit unchanged"
                }

            testCaseTask "private 100-byte socket, exclusive lock, verified UID and mode, release and restart"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let home =
                        tmp.Dir(String('x', max 1 (101 - Encoding.UTF8.GetByteCount(tmp.Path "a/server.sock"))))

                    let path = Path.Combine(home, "server.sock")
                    let cfg = Config.parseConfig "{}"B |> ok
                    use engine = new SessionEngine(home, cfg)
                    use! host = Host.StartAsync(home, engine)
                    Expect.isNone host.TcpEndpoint "Unix only"
                    Expect.equal (mode home, mode path) (0o700, 0o600) "permissions"
                    let info = UnixFileStatus.pathStatus path |> Option.get

                    Expect.equal
                        (int info.mode &&& 0xf000, info.owner)
                        (0xc000, UnixFileStatus.geteuid ())
                        "socket and UID"

                    let! health = Client.getHealth home ct
                    Expect.equal (health.protocolVersion, health.activeSessions, health.draining) (3, 0, false) "health"

                    let start () =
                        task {
                            use! _second = Host.StartAsync(home, engine)
                            ()
                        }

                    do! TestSupport.throwsTask<IOException> start "second host refused"

                    for permissions in [ 0o666; 0o4600 ] do
                        File.SetUnixFileMode(path, enum<UnixFileMode> permissions)

                        Expect.throwsT<UnauthorizedAccessException>
                            (fun () -> Client.connectUnix home |> ignore)
                            "private socket required"

                    File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)
                    do! host.DisposeAsync()
                    Expect.isFalse (File.Exists path) "unlinked"
                    use second = new SessionEngine(home, cfg)
                    use! _restarted = Host.StartAsync(home, second)
                    let! _ = Client.getHealth home ct
                    ()
                }
            testCaseTask "deep UTF-8 home uses a short private socket shared across canonical aliases"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir(String('深', 50))
                    let alias = tmp.Path "alias"
                    Directory.CreateSymbolicLink(alias, home) |> ignore
                    let path = ServerSocket.socketPath home
                    let directory = Path.GetDirectoryName path |> nonNull
                    Expect.isGreaterThan (Encoding.UTF8.GetByteCount home) 108 "beyond SUN_PATH"
                    Expect.isLessThanOrEqual (Encoding.UTF8.GetByteCount path) 100 "portable path"
                    Expect.equal (ServerSocket.socketPath alias) path "canonical home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    use! host = Host.StartAsync(home, engine)
                    Expect.equal (mode directory, mode path) (0o700, 0o600) "private endpoint"
                    use connection = Client.connectUnix alias
                    let! sessions = connection.engine.listSessions ct
                    Expect.isEmpty sessions "Unix round trip"
                    File.SetUnixFileMode(directory, enum<UnixFileMode> 0o755)

                    Expect.throwsT<UnauthorizedAccessException>
                        (fun () -> Client.connectUnix home |> ignore)
                        "reject public directory"

                    File.SetUnixFileMode(directory, enum<UnixFileMode> 0o700)
                    do! host.DisposeAsync()
                    Expect.isFalse (Directory.Exists directory) "short directory released"
                }
            testCaseTask "failed TCP startup releases socket and lock and leaves engine with caller"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    use occupied = new TcpListener(IPAddress.Loopback, 0)
                    occupied.Start()

                    let start () =
                        task {
                            use! _host =
                                Host.StartAsync(home, engine, listenTcp = (occupied.LocalEndpoint :?> IPEndPoint))

                            ()
                        }

                    do! TestSupport.throwsTask<IOException> start "port in use"
                    Expect.isFalse (File.Exists(ServerSocket.socketPath home)) "socket unlinked"
                    let! session = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    use! _host = Host.StartAsync(home, engine)
                    use connection = Client.connectUnix home
                    let! sessions = connection.engine.listSessions ct
                    Expect.equal sessions [ session ] "same lock and engine reusable"
                }
            testCaseTask "refuse public TCP and remote plaintext, invalid file types and links"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)

                    let start () =
                        task {
                            use! _host = Host.StartAsync(home, engine, listenTcp = IPEndPoint(IPAddress.Any, 0))
                            ()
                        }

                    do! TestSupport.throwsTask<ArgumentException> start "no wildcard"

                    for url in
                        [
                            "http://example.com"
                            "http://192.0.2.2"
                            "ftp://localhost"
                            "http://127.0.0.1@evil.example"
                        ] do
                        Expect.throwsT<ArgumentException>
                            (fun () -> Client.connectRemote (Uri url) "token" |> ignore)
                            url

                    use _valid = Client.connectRemote (Uri "https://example.com") "token"
                    let path = tmp.Write "home/server.sock" ""
                    File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)

                    Expect.throwsT<UnauthorizedAccessException>
                        (fun () -> Client.connectUnix home |> ignore)
                        "regular file"

                    let linked = tmp.Dir "link"
                    File.CreateSymbolicLink(Path.Combine(linked, "server.sock"), path) |> ignore
                    Expect.throwsT<UnauthorizedAccessException> (fun () -> Client.connectUnix linked |> ignore) "link"
                }
            hosted "exact Host and Bearer on every route, private token, malformed and oversized requests" true
            <| fun tmp _ host _ ->
                task {
                    let endpoint = host.TcpEndpoint.Value
                    let file = tmp.Path "home/server.token"
                    let token = File.ReadAllText(file).Trim()
                    Expect.equal (mode file, Convert.FromHexString(token).Length) (0o600, 32) "private 256-bit token"
                    use http = new HttpClient(BaseAddress = Uri $"http://{endpoint}")

                    let check meth path hostHeader auth content status =
                        task {
                            use req = new HttpRequestMessage(meth, (path: string))
                            req.Headers.Host <- hostHeader
                            req.Headers.ExpectContinue <- Nullable true
                            req.Headers.Add("Cookie", "token=" + token)

                            auth
                            |> Option.iter (fun t ->
                                req.Headers.Authorization <- AuthenticationHeaderValue("Bearer", t))

                            content
                            |> Option.iter (fun (data: byte[]) -> req.Content <- new ByteArrayContent(data))

                            use! res = http.SendAsync(req)
                            Expect.equal (int res.StatusCode) status path
                        }

                    let exact = string endpoint
                    let get = check HttpMethod.Get "/v1/health"
                    do! check HttpMethod.Get ("/v1/health?token=" + token) exact None None 401
                    do! check HttpMethod.Post "/v1/shutdown" exact None None 401
                    do! check HttpMethod.Get "/v1/sessions/id/events" exact None None 401
                    do! check HttpMethod.Delete "/v1/schedules/id" exact None None 401
                    do! get exact (Some "bad") None 401

                    for bad in [ "evil.com"; $"localhost:{endpoint.Port}"; "127.0.0.1:1" ] do
                        do! get bad (Some token) None 421

                    do! get exact (Some token) None 200

                    let post path data status =
                        check HttpMethod.Post path exact (Some token) (Some data) status

                    do! post "/v1/sessions" "{"B 400
                    do! post "/v1/sessions" "{\"cwd\":\"/\",\"cwd\":\".\"}"B 400
                    do! post "/v1/sessions" (Array.zeroCreate (Api.jsonLimit + 1)) 413
                    do! post "/v1/sessions/id/media" (Array.zeroCreate (Api.mediaLimit + 1)) 413
                    let route = "/v1/sessions/id"
                    do! post (route + "/command") """{"kind":"cancel_run","runId":"bad"}"""B 400
                    do! check HttpMethod.Get (route + "/runs/bad") exact (Some token) None 400
                    do! check HttpMethod.Get (route + "/runs/" + runId) exact (Some token) None 200
                    let history = "/v1/sessions/id/history"
                    do! check HttpMethod.Get history exact (Some token) None 404
                    tmp.Dir "home/sessions/id/meta.json" |> ignore
                    do! check HttpMethod.Get history exact (Some token) None 500
                    use connection = Client.connectRemote (nonNull http.BaseAddress) token
                    let remote = connection.engine
                    let! models = remote.listModels ct
                    Expect.equal models.Head.name "primary" "remote model"
                }
            hosted "disposing ServerClient closes both engine and schedule requests" false
            <| fun tmp _ _ _ ->
                task {
                    use connection = Client.connectUnix (tmp.Path "home")
                    let! _ = connection.engine.listSessions ct
                    let! _ = connection.manageSchedules ScheduleOp.List ct
                    connection.Dispose()

                    do!
                        TestSupport.throwsTask<ObjectDisposedException>
                            (fun () -> task { let! _ = connection.engine.listSessions ct in () })
                            "engine transport"

                    do!
                        TestSupport.throwsTask<ObjectDisposedException>
                            (fun () -> task { let! _ = connection.manageSchedules ScheduleOp.List ct in () })
                            "schedule transport"
                }

            testCaseTask "remote rejects an old protocol before sending a command"
            <| fun () ->
                task {
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server
                    use connection = Client.connectRemote (Uri url) "fixture"
                    let client = connection.engine
                    let pending = client.sendCommand "id" (SessionCommand.CancelRun runId) ct
                    let! request = accept listener
                    Expect.equal (getPath request) "/v1/health" "check before command"

                    reply
                        request
                        200
                        "application/json"
                        """{"protocolVersion":1,"binaryHash":"old","activeSessions":0,"draining":false,"hasTcpListener":false}"""

                    do!
                        TestSupport.throwsTask<InvalidDataException>
                            (fun () -> task { let! _ = pending.WaitAsync limit in () })
                            "refuse old protocol"
                }
            testCaseTask "remote SSE accepts mixed-case media type, repeated disposal and checks protocol on reconnect"
            <| fun () ->
                task {
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server
                    use connection = Client.connectRemote (Uri url) "fixture"
                    let client = connection.engine
                    use stream = (client.subscribe "id" 0L ct).GetAsyncEnumerator()
                    let pending = read stream
                    let! health = accept listener

                    reply
                        health
                        200
                        "application/json"
                        """{"protocolVersion":3,"binaryHash":"test","activeSessions":0,"draining":false,"hasTcpListener":false}"""

                    let! request = accept listener

                    reply
                        request
                        200
                        "Text/Event-Stream; charset=utf-8"
                        "event:completed\ndata:{\"runId\":\"00000000000000000000000000000000\",\"spentTokens\":0,\"cancelled\":true}\n\n"

                    let! actual = pending
                    Expect.equal actual (ServerEvent.Completed(runResult runId Outcome.Cancelled)) "parsed event"
                    do! stream.DisposeAsync()
                    do! stream.DisposeAsync()

                    use reconnect = (client.subscribe "id" 1L ct).GetAsyncEnumerator()
                    let pending = read reconnect
                    let! check = accept listener
                    Expect.equal (getPath check) "/v1/health" "check again before reopening SSE"

                    reply
                        check
                        200
                        "application/json"
                        """{"protocolVersion":1,"binaryHash":"old","activeSessions":0,"draining":false,"hasTcpListener":false}"""

                    do!
                        TestSupport.throwsTask<InvalidDataException>
                            (fun () -> task { let! _ = pending in () })
                            "incompatible replacement"
                }
            testCaseTask "supplied token file, explicit override and IPv6 literal"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    let cfg = Config.parseConfig "{}"B |> ok
                    let path = tmp.Write "custom.token" "from-file"
                    File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)

                    let ip =
                        if Socket.OSSupportsIPv6 then
                            IPAddress.IPv6Loopback
                        else
                            IPAddress.Loopback

                    for supplied in [ None; Some "override" ] do
                        use engine = new SessionEngine(home, cfg)

                        use! host =
                            Host.StartAsync(
                                home,
                                engine,
                                listenTcp = IPEndPoint(ip, 0),
                                tokenFile = path,
                                ?token = supplied
                            )

                        let! health = Client.getHealth home ct
                        Expect.isTrue health.hasTcpListener "TCP listener advertised"
                        let! stopped = Client.tryIdleUpgradeRestart home "different-binary" ct
                        Expect.isFalse stopped "automatic upgrade must preserve TCP listeners"
                        let url = Uri $"http://{host.TcpEndpoint.Value}"
                        use connection = Client.connectRemote url (defaultArg supplied "from-file")
                        let client = connection.engine
                        let! sessions = client.listSessions ct
                        Expect.isEmpty sessions "authenticated"
                        Expect.equal (File.ReadAllText path) "from-file" "override never persisted"
                        Expect.isFalse (File.Exists(tmp.Path "home/server.token")) "no default token"
                }
            for stage in [ "health"; "missing socket"; "shutdown" ] do
                testCaseTask $"concurrent idle upgrade rechecks the daemon after {stage}"
                <| fun () ->
                    task {
                        use tmp = new TempDir()
                        use timeout = new CancellationTokenSource(limit)
                        let token = timeout.Token
                        let path = ServerSocket.socketPath tmp.Root

                        use old =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        old.Bind(UnixDomainSocketEndPoint path)
                        File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)
                        old.Listen 1

                        let respond (stream: NetworkStream) (body: string) =
                            let response =
                                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"

                            stream.WriteAsync(bytes response, token)

                        let health =
                            """{"protocolVersion":1,"binaryHash":"old","activeSessions":0,"draining":false,"hasTcpListener":false}"""

                        let pending = LocalServer.ensure tmp.Root false token
                        // Either the first health probe or the final shutdown reply races the replacement.
                        let requests = if stage = "shutdown" then 3 else 1

                        for index in 1..requests do
                            use! peer = old.AcceptAsync token
                            use stream = new NetworkStream(peer)
                            use reader = new StreamReader(stream)
                            let! request = reader.ReadLineAsync token
                            let isShutdown = index = 3

                            let expected =
                                if isShutdown then
                                    "POST /v1/shutdown?ifIdle=true"
                                else
                                    "GET /v1/health"

                            Expect.equal request (expected + " HTTP/1.1") "old daemon request"
                            let mutable headers = true

                            while headers do
                                let! line = reader.ReadLineAsync token
                                headers <- not (String.IsNullOrEmpty line)

                            if index < requests then
                                do! respond stream health
                            elif stage = "missing socket" then
                                File.Delete path
                                do! respond stream health
                                let! active = pending.WaitAsync token
                                Expect.isFalse active "no daemon, no auto-start"
                            else
                                let engine = new SessionEngine(tmp.Root, Config.parseConfig "{}"B |> ok)

                                use! _winner =
                                    Host.StartAsync(
                                        tmp.Root,
                                        engine,
                                        binaryHash = LocalServer.binaryHash.Value,
                                        ct = token
                                    )

                                do! respond stream (if isShutdown then "{}" else health)
                                let! active = pending.WaitAsync token
                                Expect.isTrue active "connected to compatible winner"
                    }
            hosted "idle upgrade refuses a busy session, then latches drain and shuts down" false
            <| fun tmp provider host client ->
                task {
                    let home = tmp.Path "home"
                    let! same = Client.tryIdleUpgradeRestart home "old" ct
                    Expect.isFalse same "unchanged"
                    let! s = client.createSession (create (tmp.Dir "repo")) ct
                    do! command client s.meta.id (SessionCommand.UserInput("active", []))
                    let! request = accept provider
                    let! _ = readBody request
                    let! busy = Client.tryIdleUpgradeRestart home "new" ct
                    Expect.isFalse busy "409"
                    let! health = Client.getHealth home ct
                    Expect.equal (health.activeSessions, health.draining) (1, false) "still serving"
                    reply request 200 "text/event-stream" (answer "done")
                    let! _ = idle client s.meta.id
                    let! stopped = Client.tryIdleUpgradeRestart home "new" ct
                    Expect.isTrue stopped "200"
                    do! host.Completion.WaitAsync limit
                    Expect.isFalse (File.Exists(tmp.Path "home/server.sock")) "released"
                }
        ]

let private sessions =
    testList
        "e2e.server"
        [
            hosted "writer routes distinguish an external lease from a missing session" true
            <| fun tmp _ host _ ->
                task {
                    let home = tmp.Path "home"
                    use owner = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    let! root = owner.CreateSession(create (tmp.Dir "repo"), ct)
                    do! owner.DisposeAsync()

                    use http =
                        new HttpClient(BaseAddress = Uri $"http://{host.TcpEndpoint.Value}", Timeout = limit)

                    let token = File.ReadAllText(tmp.Path "home/server.token").Trim()
                    http.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)

                    let check id expected =
                        task {
                            let url = $"/v1/sessions/{id}"

                            use! events =
                                http.GetAsync(url + "/events", HttpCompletionOption.ResponseHeadersRead)

                            Expect.equal events.StatusCode expected "subscribe"
                            use body = new ByteArrayContent("GIF89a"B)
                            use! media = http.PostAsync(url + "/media", body)
                            Expect.equal media.StatusCode expected "upload"
                            use! deletion = http.DeleteAsync url
                            Expect.equal deletion.StatusCode expected "delete"
                        }

                    use _lease = SessionWriter.OpenExisting(home, root.meta.id) |> ok |> fst
                    do! check root.meta.id HttpStatusCode.Conflict
                    do! check "missing" HttpStatusCode.NotFound
                    tmp.Dir "home/sessions/no-meta" |> ignore
                    do! check "no-meta" HttpStatusCode.NotFound
                    use! missing = http.GetAsync "/v1/sessions/no-meta/history"
                    Expect.equal missing.StatusCode HttpStatusCode.NotFound "cold metadata read"

                    File.Delete(Path.Combine(home, "sessions", root.meta.id, "history.jsonl"))
                    use! missingHistory = http.GetAsync $"/v1/sessions/{root.meta.id}/history"
                    Expect.equal missingHistory.StatusCode HttpStatusCode.NotFound "cold missing history"
                }

            testCaseTask "history reads return conflict during deletion and not found after deletion"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let provider, url = LoopbackHttp.listenHttp ()
                    use listener = provider
                    let home = tmp.Dir "home"

                    let waiting =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let fetch _ (_: CancellationToken) =
                        task {
                            waiting.SetResult()
                            do! release.Task.WaitAsync limit
                            return Error "stopped"
                        }

                    use engine = new SessionEngine(home, config url, fetch)

                    use! host =
                        Host.StartAsync(home, engine, listenTcp = IPEndPoint(IPAddress.Loopback, 0))

                    use http =
                        new HttpClient(BaseAddress = Uri $"http://{host.TcpEndpoint.Value}", Timeout = limit)

                    let token = File.ReadAllText(tmp.Path "home/server.token").Trim()
                    http.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)

                    let! root =
                        engine.CreateSession(
                            { create (tmp.Dir "repo") with
                                autonomy = Some Autonomy.Full
                            },
                            ct
                        )

                    let id = root.meta.id
                    let path = $"/v1/sessions/{id}/history"
                    let! started = engine.SendCommand(id, SessionCommand.UserInput("start", []), ct)
                    Expect.isTrue started.IsStarted "active run"

                    let! _ =
                        exchange listener (calls [ "web_fetch", """{"url":"https://example.org/"}""" ])

                    do! waiting.Task.WaitAsync limit
                    let deletion = engine.DeleteSession(id, ct)

                    try
                        use! response = http.GetAsync path
                        Expect.equal response.StatusCode HttpStatusCode.Conflict "deletion in progress"
                    finally
                        release.TrySetResult() |> ignore

                    do! deletion.WaitAsync limit
                    use! missing = http.GetAsync path
                    Expect.equal missing.StatusCode HttpStatusCode.NotFound "deleted"
                }

            testCaseTask "questions round trip through live HTTP, SSE and reconnect snapshots"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let listener, url = LoopbackHttp.listenHttp ()
                    use provider = listener
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, config url)
                    use! _host = Host.StartAsync(home, engine)
                    use connection = Client.connectUnix home
                    let client = connection.engine
                    let! root = client.createSession (create (tmp.Dir "repo")) ct
                    let id = root.meta.id
                    do! command client id (SessionCommand.UserInput("ask", []))
                    let! pending = accept provider
                    let! _ = readBody pending
                    use stream = (client.subscribe id 0L ct).GetAsyncEnumerator()
                    let! _ = snapshot stream

                    let q =
                        {
                            questionId = "q"
                            sessionId = id
                            agentName = "root"
                            prompt = "Pick"
                            options = [ "one"; "two" ]
                        }

                    let waiting = engine.RequestQuestion(q, ct)
                    let! required = read stream
                    Expect.equal required (ServerEvent.QuestionRequired q) "required"
                    let! h = client.getHistory id 0L ct
                    Expect.equal h.pendingQuestions (Map [ "q", q ]) "pending snapshot"
                    use reconnect = (client.subscribe id h.snapshotSeq ct).GetAsyncEnumerator()
                    let! snap = snapshot reconnect
                    Expect.equal snap.pendingQuestions h.pendingQuestions "reconnected"
                    let answerCommand = SessionCommand.AnswerQuestion("q", "free text")
                    do! command client id answerCommand
                    let! result = waiting.WaitAsync limit
                    Expect.equal result (Ok "free text") "answer delivered"
                    let! resolved = read stream
                    Expect.equal resolved (ServerEvent.QuestionResolved "q") "resolved"
                    let! again = client.sendCommand id answerCommand ct
                    Expect.isTrue again.IsRefused "single use"
                    use canceled = new CancellationTokenSource()
                    let second = engine.RequestQuestion({ q with questionId = "other" }, canceled.Token)
                    canceled.Cancel()

                    do!
                        TestSupport.throwsTask<OperationCanceledException>
                            (fun () -> task { let! _ = second in () })
                            "cancelled"

                    let! after = client.getHistory id 0L ct
                    Expect.isEmpty after.pendingQuestions "cleared"
                    Expect.equal after.entries h.entries "ephemeral"
                    reply pending 200 "text/event-stream" (answer "ok")
                    let! _ = idle client id
                    ()
                }

            hosted "media route accepts a valid 1.5 MiB GIF above the JSON body limit" false
            <| fun tmp _ _ client ->
                task {
                    let! s = client.createSession (create (tmp.Dir "repo")) ct
                    // Insert a GIF comment extension made of 255-byte sub-blocks before the trailer.
                    let pixel =
                        Convert.FromBase64String "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAkQBADs="

                    use gif = new MemoryStream()
                    gif.Write(pixel, 0, pixel.Length - 1)
                    gif.Write [| 0x21uy; 0xfeuy |]
                    let block = Array.create 256 (byte 'x')
                    block[0] <- 255uy

                    for _ in 1..6144 do
                        gif.Write block

                    gif.Write [| 0uy; 0x3buy |]
                    let! media = client.uploadMedia s.meta.id { bytes = gif.ToArray() } ct
                    Expect.equal (media.mimeType, media.bytes) ("image/gif", gif.Length) "complete upload"
                    use! stored = client.getMedia s.meta.id media.fileId ct
                    Expect.equal stored.Length gif.Length "complete download"
                }
            hosted "SSE broadcasts atomic metadata and recovers it without a history change" false
            <| fun tmp _ _ client ->
                task {
                    let! root = client.createSession (create (tmp.Dir "repo")) ct
                    let id = root.meta.id
                    use stream = (client.subscribe id 0L ct).GetAsyncEnumerator()
                    let! first = snapshot stream
                    Expect.equal first.meta root.meta "initial metadata"

                    let invalid =
                        SessionCommand.UpdateSettings [ Setting.Plan true; Setting.Model "invalid" ]

                    let! rejected = client.sendCommand id invalid ct
                    Expect.isTrue rejected.IsRefused "invalid batch"
                    let changes = [ Setting.Plan true; Setting.Autonomy Autonomy.Full ]
                    do! command client id (SessionCommand.UpdateSettings changes)
                    let! status = client.getHistory id first.snapshotSeq ct
                    let! changed = read stream
                    Expect.equal changed (ServerEvent.MetadataChanged status.meta) "single publication"
                    Expect.equal (status.meta.readOnly, status.meta.autonomy) (true, Autonomy.Full) "batch applied"
                    do! command client id (SessionCommand.Rename "updated")
                    let! renamed = read stream
                    use reconnect = (client.subscribe id first.snapshotSeq ct).GetAsyncEnumerator()
                    let! restored = snapshot reconnect
                    Expect.equal restored.meta.title "updated" "latest title"
                    Expect.equal restored.snapshotSeq first.snapshotSeq "same cursor"
                    Expect.equal renamed (ServerEvent.MetadataChanged restored.meta) "reconnect agrees with live state"
                }

            hosted "sessions, media, settings, commands, history and fork" false
            <| fun tmp provider _ client ->
                task {
                    let! models = client.listModels ct
                    Expect.equal models (config "").models "configured models"
                    let! s = client.createSession (create (tmp.Dir "repo")) ct
                    let id = s.meta.id
                    let! sessions = client.listSessions ct
                    Expect.equal sessions [ s ] "root metadata"
                    let run = command client id

                    let settings =
                        [
                            Setting.Model "primary"
                            Setting.Autonomy Autonomy.Full
                            Setting.Plan true
                            Setting.AddDir(tmp.Dir "extra", true)
                        ]

                    do! run (SessionCommand.UpdateSettings settings)

                    let! ref = client.uploadMedia id { bytes = "GIF89a"B } ct
                    use! image = client.getMedia id ref.fileId ct
                    use buffer = new MemoryStream()
                    do! image.CopyToAsync buffer
                    Expect.sequenceEqual (buffer.ToArray()) "GIF89a"B "binary download"
                    do! run (SessionCommand.UserInput("first", [ ref ]))
                    let! _ = exchange provider (answer "main")
                    let! h = idle client id
                    Expect.equal h.entries.Head.event (Event.Input(User, "first", [ ref ])) "image reference"
                    let side = client.sendCommand id (SessionCommand.Btw "why?") ct
                    let! _ = exchange provider (answer "because")
                    let! response = side
                    Expect.equal response (CommandReply.Answer "because") "private reply"
                    let compact = run (SessionCommand.Compact(Some "brief"))
                    let! body = exchange provider (answer "summary")
                    Expect.stringContains body "brief" "focus"
                    do! compact
                    let! compacted = client.getHistory id h.snapshotSeq ct
                    Expect.equal compacted.entries.Length 1 "only compaction"
                    let! refused = client.sendCommand id (SessionCommand.Rewind 1L) ct
                    Expect.isTrue refused.IsRefused "not settled"
                    do! run (SessionCommand.Rewind h.snapshotSeq)
                    do! run (SessionCommand.Rename "new name")
                    let! fork = client.sendCommand id (SessionCommand.Fork h.snapshotSeq) ct

                    match fork with
                    | CommandReply.Forked f ->
                        Expect.equal
                            (f.meta.title, f.meta.readOnly, f.meta.autonomy)
                            ("new name", true, Autonomy.Full)
                            "inherited settings"

                        Expect.equal f.meta.addDirs.Length 1 "extra directory"
                        let! copy = client.getHistory f.meta.id 0L ct
                        Expect.equal copy.entries h.entries "fork prefix"
                        do! client.deleteSession f.meta.id ct
                    | CommandReply.Started _
                    | CommandReply.Accepted
                    | CommandReply.Refused _
                    | CommandReply.Answer _ -> failtest "fork failed"

                    let! killed = client.sendCommand id (SessionCommand.KillProc "unknown") ct
                    Expect.isTrue killed.IsRefused "unknown process"
                    do! run SessionCommand.Cancel
                    do! client.deleteSession id ct
                    let! empty = client.listSessions ct
                    Expect.isEmpty empty "deleted"
                }
            hosted "SSE snapshot, steer, live deltas, pending approval reconnect and resolution" false
            <| fun tmp provider _ client ->
                task {
                    let! s = client.createSession (create (tmp.Dir "repo")) ct
                    let id = s.meta.id
                    use timeout = new CancellationTokenSource(limit)
                    use first = (client.subscribe id 0L timeout.Token).GetAsyncEnumerator()
                    let! initial = snapshot first
                    Expect.equal initial.snapshotSeq 0L "first snapshot"
                    do! command client id (SessionCommand.UserInput("first", []))
                    let! req = accept provider
                    let! _ = readBody req
                    do! command client id (SessionCommand.Steer "also")
                    reply req 200 "text/event-stream" (answer "first response")
                    let! second = exchange provider (calls [ shell ])
                    Expect.stringContains second "also" "steer forwarded"
                    let events = ResizeArray<ServerEvent>()

                    while not (events |> Seq.exists _.IsApprovalRequired) do
                        let! e = read first
                        events.Add e

                    let! pending = client.getHistory id 1L ct
                    let active = pending.activeRunId.Value
                    Expect.contains events (ServerEvent.Delta(active, id, "root", "first response")) "live delta"
                    Expect.equal (Seq.exactlyOne pending.pendingApprovals.Values).runId active "approval belongs to run"
                    let! running = client.getRun id active ct
                    Expect.equal running RunState.Running "running"
                    Expect.equal pending.pendingApprovals.Count 1 "pending"
                    Expect.equal pending.status SessionStatus.NeedsApproval "paused"
                    let! busy = client.sendCommand id (SessionCommand.UserInput("rejected", [])) ct
                    Expect.equal busy (CommandReply.Refused "SessionBusy") "no implicit steering during approval"
                    Expect.isTrue (pending.entries |> List.forall (fun e -> e.seq > 1L)) "strict cursor"
                    timeout.Cancel()
                    use resumed = (client.subscribe id 1L ct).GetAsyncEnumerator()
                    let! again = snapshot resumed
                    Expect.equal again pending "reconnect"
                    let key = Seq.exactlyOne again.pendingApprovals.Keys
                    do! command client id (SessionCommand.Approve(key, Deny(Some "declined")))
                    let! result = exchange provider (answer "settled")
                    Expect.stringContains result "declined" "denial"
                    let live = ResizeArray<ServerEvent>()

                    while not (live |> Seq.exists _.IsCompleted) do
                        let! e = read resumed
                        live.Add e

                    Expect.contains live (ServerEvent.ApprovalResolved key) "resolved"
                    let expected = runResult active (Outcome.Finished "settled")
                    Expect.contains live (ServerEvent.Completed expected) "completed"
                    let! cached = client.getRun id active ct
                    Expect.equal cached (RunState.Completed expected) "same result over HTTP"
                    let! tail = client.getHistory id pending.snapshotSeq ct
                    let committed = tail.entries |> List.map ServerEvent.EntryCommitted
                    Expect.sequenceEqual (live |> Seq.filter _.IsEntryCommitted) committed "no gaps or duplicates"
                    Expect.isEmpty tail.pendingApprovals "cleared"
                }
            hosted "stalled TCP event reader does not block the engine, Unix reconnect catches up" true
            <| fun tmp provider host client ->
                task {
                    let endpoint = host.TcpEndpoint.Value
                    let token = File.ReadAllText(tmp.Path "home/server.token").Trim()
                    let! s = client.createSession (create (tmp.Dir "repo")) ct
                    let id = s.meta.id
                    use http = new HttpClient(BaseAddress = Uri $"http://{endpoint}")
                    http.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)

                    use! stalled =
                        http.GetAsync($"/v1/sessions/{id}/events", HttpCompletionOption.ResponseHeadersRead)

                    Expect.equal (nonNull stalled.Content.Headers.ContentType).MediaType "text/event-stream" "SSE"
                    Expect.isTrue (nonNull stalled.Headers.CacheControl).NoCache "no cache"

                    Expect.equal
                        (stalled.Headers.GetValues("X-Accel-Buffering") |> Seq.exactlyOne)
                        "no"
                        "no proxy buffering"

                    do! command client id (SessionCommand.UserInput("long", []))

                    let chunk =
                        event "response.output_text.delta" (fun w -> str w "delta" (String('z', 4096)))

                    let! _ = exchange provider (String.replicate 1050 chunk + finish)
                    let! completed = idle client id
                    Expect.equal completed.snapshotSeq 2L "model finished"
                    stalled.Dispose()
                    use retry = (client.subscribe id 1L ct).GetAsyncEnumerator()
                    let! caught = snapshot retry
                    Expect.equal caught.entries completed.entries.Tail "large frame reconnect"
                    let! health = Client.getHealth (tmp.Path "home") ct
                    Expect.equal health.activeSessions 0 "responsive"
                }
            hosted "TCP discards forged env, Unix forwards allowlisted locale" true
            <| fun tmp provider host client ->
                task {
                    let endpoint = host.TcpEndpoint.Value
                    let token = File.ReadAllText(tmp.Path "home/server.token").Trim()
                    use connection = Client.connectRemote (Uri $"http://{endpoint}") token
                    let remote = connection.engine

                    let s =
                        { create (tmp.Dir "repo") with
                            autonomy = Some Autonomy.Full
                            env = Map.ofList [ "LANG", "test-local-only"; "FAKE_KEY", "blocked" ]
                        }

                    use raw = new HttpClient()
                    raw.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)
                    use body = new ByteArrayContent(Api.encode SessionCreate.write s)
                    use! response = raw.PostAsync($"http://{endpoint}/v1/sessions", body)
                    let! data = response.Content.ReadAsByteArrayAsync()
                    let forged = Api.decode Api.summary data
                    let! local = client.createSession s ct
                    let! viaRemote = remote.createSession s ct

                    for session, forwarded in [ local, true; viaRemote, false; forged, false ] do
                        do! command remote session.meta.id (SessionCommand.UserInput("env", []))

                        let! _ =
                            exchange
                                provider
                                (calls [ "shell", """{"op":"exec","cmd":"echo LOC=$LANG KEY=$FAKE_KEY"}""" ])

                        let! next = exchange provider (answer "done")
                        Expect.stringContains next "LOC=" "ran shell"
                        Expect.equal (next.Contains "LOC=test-local-only") forwarded "client locale"
                        Expect.isFalse (next.Contains "blocked") "secret filtered"
                        let! _ = idle remote session.meta.id
                        ()
                }
            hosted "delete cancels the live child and removes root, child and shared directory" false
            <| fun tmp provider _ client ->
                task {
                    let! s =
                        client.createSession
                            { create (tmp.Dir "repo") with
                                autonomy = Some Autonomy.Full
                            }
                            ct

                    let id = s.meta.id
                    do! command client id (SessionCommand.UserInput("tree", []))

                    let! _ =
                        exchange
                            provider
                            (calls
                                [
                                    "agent", """{"op":"spawn","name":"worker","task":"pending"}"""
                                    "agent", """{"op":"wait","mode":"all"}"""
                                ])

                    let! req = accept provider
                    let! _ = readBody req
                    let! h = client.getHistory id 0L ct
                    let child = h.activeChildren |> List.exactlyOne
                    do! client.deleteSession id ct

                    for dir in
                        [
                            $"home/sessions/{id}"
                            $"home/sessions/{child.sessionId}"
                            $"home/shared/{id}"
                        ] do
                        Expect.isFalse (Directory.Exists(tmp.Path dir)) dir
                }
        ]

let private wire =
    testList
        "unit.server"
        [
            test "v3 requires health, question and command fields" {
                Expect.equal Protocol.version 3 "wire version"

                let check read data =
                    Expect.throwsT<Text.Json.JsonException> (fun () -> Api.decode read (bytes data) |> ignore) data

                check Api.health """{"protocolVersion":3,"binaryHash":"test","activeSessions":0,"draining":false}"""
                let command = Api.command "session"
                check command """{"kind":"answer_question","answer":"yes"}"""
                check command """{"kind":"answer_question","questionId":"q"}"""
                check command """{"kind":"user","text":"x"}"""
                let answer = SessionCommand.AnswerQuestion("q", "yes")
                Expect.equal (Api.encode Api.writeCommand answer |> Api.decode command) answer "round trip"
            }
            test "run cancellation has its own wire kind and version checks protect other listeners" {
                let cancel = SessionCommand.CancelRun runId
                let data = Api.encode Api.writeCommand cancel
                Expect.equal (Api.decode (getString "kind") data) "cancel_run" "not the unconditional cancel"
                Expect.equal (Api.decode (Api.command "session") data) cancel "round trip"

                Expect.equal
                    (Api.decode (Api.command "session") """{"kind":"cancel"}"""B)
                    SessionCommand.Cancel
                    "session cancel"

                for state in
                    [
                        RunState.Unknown
                        RunState.Running
                        RunState.Completed
                            { runResult runId Outcome.Cancelled with
                                spentTokens = 12345678901L
                            }
                    ] do
                    Expect.equal (Api.encode Api.writeRunState state |> Api.decode Api.runState) state "run state"

                let old =
                    {
                        protocolVersion = 1
                        activeSessions = 0
                        binaryHash = "same"
                        draining = false
                        hasTcpListener = false
                    }

                Expect.isTrue (Protocol.canUpgrade "same" old) "old protocol alone triggers idle upgrade"
                Expect.isFalse (Protocol.canUpgrade "new" { old with hasTcpListener = true }) "preserve TCP"
                Expect.isFalse (Protocol.canUpgrade "new" { old with protocolVersion = 4 }) "no downgrade"
            }
            testCaseTask "single line SSE, comments and all outcome variants survive sequential parsing"
            <| fun () ->
                task {
                    let events =
                        [
                            ServerEvent.Delta(runId, "child-a", "a", "alpha\n\rβ")
                            ServerEvent.ChildStarted
                                {
                                    name = "worker"
                                    sessionId = "child"
                                    parentId = "root"
                                }
                            ServerEvent.ChildStopped "child"
                            ServerEvent.ProcStarted { procId = "p"; launchCommand = "cat" }
                            ServerEvent.ProcStopped "p"
                            ServerEvent.QuestionRequired
                                {
                                    questionId = "q"
                                    sessionId = "root"
                                    agentName = "root"
                                    prompt = "Which?"
                                    options = [ "a"; "b" ]
                                }
                            ServerEvent.QuestionResolved "q"
                            ServerEvent.Error "failure"
                            ServerEvent.StatusChanged SessionStatus.Working
                            ServerEvent.ToolEvent(
                                runId,
                                "child-b",
                                "a",
                                ToolEvent.Started
                                    {
                                        id = "id"
                                        name = "read"
                                        args = "{}"
                                    }
                            )
                            for outcome in
                                [
                                    Outcome.Finished "ok"
                                    Outcome.NeedsUser "ask"
                                    Outcome.Cancelled
                                    Outcome.Failed "error"
                                    Outcome.Exhausted
                                ] do
                                ServerEvent.Completed(runResult runId outcome)
                        ]

                    use raw = new MemoryStream()
                    raw.Write ": heartbeat\r\n\r\n"B

                    for e in events do
                        let frame = Api.frame e
                        Expect.equal (Encoding.UTF8.GetString(frame).Split('\n').Length) 4 "exact SSE framing"
                        raw.Write frame

                    raw.Position <- 0L

                    let pipe =
                        PipeReader.Create(raw, StreamPipeReaderOptions(bufferSize = 16, minimumReadSize = 1))

                    for e in events do
                        let! actual = Api.nextEvent Api.responseLimit pipe ct
                        Expect.equal actual (Some e) "event"

                    let! eof = Api.nextEvent Api.responseLimit pipe ct
                    Expect.isNone eof "EOF"
                    do! pipe.CompleteAsync()
                }
            testCaseTask "SSE advances a backpressured pipe on each byte through CRLF and UTF-8"
            <| fun () ->
                task {
                    let wire = bytes "event:error\r\ndata: {\r\ndata:\"error\":\"你好🙂\"}\r\n\r\n"
                    let pipe = Pipe(PipeOptions(pauseWriterThreshold = 1L, resumeWriterThreshold = 1L))
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let token = deadline.Token

                    try
                        let next = Api.nextEvent wire.Length pipe.Reader token

                        for i in 0 .. wire.Length - 1 do
                            let! _ = pipe.Writer.WriteAsync(ReadOnlyMemory(wire, i, 1), token)
                            ()

                        let! actual = next
                        Expect.equal actual (Some(ServerEvent.Error "你好🙂")) "exact limit, bytewise delivery"
                    finally
                        pipe.Writer.Complete()
                        pipe.Reader.Complete()
                }
            testCaseTask "reject unterminated and oversized SSE frames before decoding"
            <| fun () ->
                task {
                    let parse data () =
                        task {
                            use raw = new MemoryStream(data: byte[])
                            let pipe = PipeReader.Create raw

                            try
                                let! _ = Api.nextEvent 64 pipe ct
                                ()
                            finally
                                pipe.Complete()
                        }

                    for raw in [ Array.create 65 65uy; bytes (String('x', 63) + "\n\n") ] do
                        try
                            do! parse raw ()
                            failtest "oversized frame accepted"
                        with :? InvalidDataException as ex ->
                            Expect.equal ex.Message "SSE frame too large." "wire limit includes blank line"

                    for raw in [ "event: snapshot\ndata: {"B; "event:error\ndata:{\"error\":\"ok\"}\n"B ] do
                        try
                            do! parse raw ()
                            failtest "partial frame accepted"
                        with :? EndOfStreamException as ex ->
                            Expect.equal ex.Message "Truncated SSE frame." "EOF requires a blank line"
                }
            testCaseTask "SSE accepts optional spaces and multiline data but rejects malformed outcomes"
            <| fun () ->
                task {
                    let parse text =
                        task {
                            use raw = new MemoryStream(bytes text)

                            let pipe =
                                PipeReader.Create(raw, StreamPipeReaderOptions(bufferSize = 8, minimumReadSize = 1))

                            try
                                return! Api.nextEvent Api.responseLimit pipe ct
                            finally
                                pipe.Complete()
                        }

                    let! actual =
                        parse
                            "event:delta\r\ndata:{\"runId\":\"00000000000000000000000000000000\",\"agentId\":\"child-a\",\"agentName\":\"a\",\r\ndata: \"text\":\"ok\"}\r\n\r\n"

                    Expect.equal actual (Some(ServerEvent.Delta(runId, "child-a", "a", "ok"))) "multiple data lines"

                    for kind, body in
                        [
                            "delta", "\"text\":\"bad\""
                            "tool", "\"started\":{\"id\":\"id\",\"name\":\"read\",\"args\":\"{}\"}"
                        ] do
                        for field in [ ""; "\"agentId\":null,"; "\"agentId\":42,"; "\"agentId\":\"\"," ] do
                            let invalid () =
                                task {
                                    let! _ =
                                        parse
                                            $"event:{kind}\ndata:{{\"runId\":\"{runId}\",\"agentName\":\"worker\",{field}{body}}}\n\n"

                                    ()
                                }

                            do! TestSupport.throwsTask<Text.Json.JsonException> invalid "agentId required"

                    for data in
                        [
                            "[]"
                            """{"failed":"a","failed":"b"}"""
                            """{"finished":"ok","failed":"bad","exhausted":true}"""
                            """{"cancelled":true,"exhausted":true}"""
                        ] do
                        let invalid () =
                            task {
                                let! _ = parse $"event:completed\ndata:{data}\n\n"
                                ()
                            }

                        do! TestSupport.throwsTask<Text.Json.JsonException> invalid data
                }
            test "history preserves replay scope, nested tool blocks, active procs and latest note" {
                let opaque =
                    ContentBlock.Opaque(
                        {
                            provider = "p"
                            model = "m"
                            accountDigest = "a"
                            prefixDigest = Some "d"
                        },
                        "payload"
                    )

                let h =
                    {
                        meta =
                            {
                                id = "sample"
                                role = SessionRole.Root
                                parentId = None
                                childName = None
                                template = None
                                readOnly = true
                                title = "sample"
                                cwd = "/"
                                addDirs = []
                                model = "primary"
                                autonomy = Autonomy.Full
                                worktree = None
                                createdAt = DateTimeOffset.UnixEpoch
                                updatedAt = DateTimeOffset.UtcNow
                            }
                        snapshotSeq = 3L
                        status = SessionStatus.Working
                        latestNote = Some "note"
                        activeRunId = Some runId
                        pendingApprovals = Map.empty
                        pendingQuestions = Map.empty
                        activeChildren = []
                        activeProcs = [ { procId = "p"; launchCommand = "cmd" } ]
                        entries =
                            [
                                {
                                    seq = 1L
                                    event =
                                        Event.ModelTurn(
                                            TurnContent.ToolCalls
                                                [
                                                    TurnBlock.Content opaque
                                                    TurnBlock.Call { id = "c"; name = "t"; args = "{}" }
                                                ],
                                            None
                                        )
                                }
                                {
                                    seq = 2L
                                    event = Event.ModelTurn(TurnContent.Truncated [ opaque ], None)
                                }
                                {
                                    seq = 3L
                                    event = Event.ModelTurn(TurnContent.Refused "no", None)
                                }
                            ]
                    }

                let raw = Api.encode Api.writeHistory h
                Expect.equal (Api.decode Api.history raw) h "full snapshot"

                let missing =
                    Encoding.UTF8.GetString(raw).Replace("\"pendingQuestions\":{},", "", StringComparison.Ordinal)

                Expect.throwsT<Text.Json.JsonException>
                    (fun () -> Api.decode Api.history (bytes missing) |> ignore)
                    "mandatory questions"
            }
        ]

let tests = testList "server" [ wire; transport; sessions ]
