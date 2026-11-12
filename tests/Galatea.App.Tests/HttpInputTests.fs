module Galatea.App.HttpInputTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Runtime
open Galatea.Tui

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private kind (item: JsonElement) = item.GetProperty("kind").GetString()

let private ready directory (server: Task<Result<'a, string>>) =
    let until = DateTime.UtcNow.AddSeconds 5.

    while (BackendDiscovery.read directory).IsNone
          && not server.IsCompleted
          && DateTime.UtcNow < until do
        Thread.Sleep 5

    if server.IsCompleted then
        server.GetAwaiter().GetResult() |> ok |> ignore

    BackendDiscovery.read directory
    |> Option.defaultWith (fun () -> failtest "backend did not publish discovery")

let private withBackend maximum action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-http-" + Guid.NewGuid().ToString("N"))

    let directory = Path.Combine(root, "data")
    Directory.CreateDirectory root |> ignore
    AgentDirectory.initialize directory

    use stop = new CancellationTokenSource()

    let server =
        AgentHost.standalone directory (fun _ -> HttpInput.create directory maximum ignore) stop.Token

    try
        action root directory (ready directory server) server stop
    finally
        stop.Cancel()

        server.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
        |> ok
        |> ignore

        Directory.Delete(root, true)

let private client (endpoint: BackendEndpoint) key =
    let client =
        new HttpClient(BaseAddress = Uri endpoint.endpoint, Timeout = TimeSpan.FromSeconds 10.)

    client.DefaultRequestHeaders.Authorization <- Headers.AuthenticationHeaderValue("Bearer", key)
    client

let private post (client: HttpClient) raw =
    use body = new StringContent(raw, Encoding.UTF8, "application/json")
    use response = client.PostAsync("request", body).GetAwaiter().GetResult()
    let text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

    if text = "" then
        response.StatusCode, Unchecked.defaultof<JsonElement>
    else
        use document = JsonDocument.Parse text
        response.StatusCode, document.RootElement.Clone()

let private events (client: HttpClient) =
    client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult()

let private receive (reader: LineReader) predicate =
    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
    let items = ResizeArray<JsonElement>()

    while not (items |> Seq.exists predicate) do
        let line =
            reader.Read(deadline.Token).GetAwaiter().GetResult()
            |> Option.defaultWith (fun () -> failtest "event stream closed")
            |> ok

        if not (String.IsNullOrWhiteSpace line) then
            use item = JsonDocument.Parse line
            items.Add(item.RootElement.Clone())

    List.ofSeq items

let tests =
    testList
        "HTTP input"
        [ testList
              "integration"
              [ testCase "request faults stop the host without another connection"
                <| fun () ->
                    for fault in
                        ([ StoreFailure(InvalidOperationException "injected ledger fault")
                           IOException "injected ledger fault"
                           InvalidDataException "injected ledger fault"
                           ArgumentException "injected ledger fault"
                           JsonException "injected ledger fault" ]
                        : exn list) do
                        let directory =
                            Path.Combine(Path.GetTempPath(), "galatea-http-fatal-" + Guid.NewGuid().ToString("N"))

                        Directory.CreateDirectory directory |> ignore
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        use entered = new ManualResetEventSlim()
                        use release = new ManualResetEventSlim()

                        try
                            use transport = HttpInput.create directory 2 ignore
                            let mutable joined = false

                            let handlers =
                                { request =
                                    ClientHandlers.respond (fun request _ ->
                                        if Request.id request = "hold" then
                                            entered.Set()

                                            if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                                failtest "scheduler was not cancelled before transport cleanup"

                                            Error "stopped"
                                        else
                                            raise fault)
                                  failed = ignore
                                  waitForCompletion = fun _ _ -> Task.FromResult(Ok())
                                  snapshots = fun () -> [] }

                            let scheduler token =
                                task {
                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                    with :? OperationCanceledException ->
                                        ()

                                    joined <- true
                                    release.Set()
                                }

                            let server =
                                AgentHost.runLifecycle
                                    scheduler
                                    (fun failed token -> transport.Run({ handlers with failed = failed }, token))
                                    (fun () -> false)
                                    ignore
                                    stop.Token

                            let endpoint = ready directory server
                            use caller = client endpoint endpoint.accessKey

                            let held =
                                Task.Run(fun () ->
                                    try
                                        post
                                            caller
                                            """{"kind":"control","id":"hold","control":"pause","session":"main"}"""
                                        |> ignore
                                    with :? HttpRequestException ->
                                        ())

                            Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 3.)) "another request is still running"

                            try
                                post caller """{"kind":"control","id":"fault","control":"pause","session":"main"}"""
                                |> ignore
                            with :? HttpRequestException ->
                                ()

                            let result = server.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()

                            match result with
                            | Error message ->
                                Expect.stringContains
                                    message
                                    "injected ledger fault"
                                    "the original failure survives shutdown"
                            | Ok() -> failtest "handler failure was hidden"

                            held.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                            Expect.isTrue joined "host cancels and joins its scheduler"
                            Expect.isNone (BackendDiscovery.read directory) "failed endpoint is removed"
                        finally
                            release.Set()
                            stop.Cancel()
                            Directory.Delete(directory, true)

                testCase "authorized quit stops the shared host and preserves unfinished Goals"
                <| fun () ->
                    withBackend 2 (fun root directory endpoint server _ ->
                        use unauthorized = client endpoint "unknown"
                        let denied, _ = post unauthorized """{"kind":"quit_agent","id":"denied"}"""

                        Expect.equal
                            denied
                            HttpStatusCode.Unauthorized
                            "host shutdown requires existing client authority"

                        Expect.isFalse server.IsCompleted "unauthorized request cannot stop the host"
                        use caller = client endpoint endpoint.accessKey

                        let _, admitted =
                            post
                                caller
                                (JsonSerializer.Serialize
                                    {| kind = "message"
                                       id = "first"
                                       session = "main"
                                       workdir = root
                                       text = "hello" |})

                        Expect.equal (kind admitted) "accepted" "Session exists"

                        let session =
                            admitted.GetProperty("session").GetString()
                            |> Option.ofObj
                            |> Option.get
                            |> Galatea.Core.SessionId.tryParse
                            |> ok

                        let _, goal =
                            post
                                caller
                                """{"kind":"control","id":"goal","session":"main","control":"goal","expected_revision":0,"objective":"Finish later"}"""

                        Expect.equal (kind goal) "accepted" "Goal accepted"

                        try
                            use body =
                                new StringContent(
                                    """{"kind":"quit_agent","id":"quit"}""",
                                    Encoding.UTF8,
                                    "application/json"
                                )

                            use response = caller.PostAsync("request", body).GetAwaiter().GetResult()
                            response.EnsureSuccessStatusCode() |> ignore

                            let quitting =
                                response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                                |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes
                                |> Result.defaultWith (fun detail -> raise (InvalidDataException detail))

                            Expect.equal
                                quitting
                                (Notification.Quitting "quit")
                                "receipt confirms requested shutdown only"
                        with
                        | :? HttpRequestException -> () // Shutdown may close HTTP before its receipt.
                        | :? IOException
                        | :? InvalidDataException -> ()

                        Expect.isTrue
                            (server.WaitAsync(TimeSpan.FromSeconds 8.).GetAwaiter().GetResult() |> ok)
                            "shared host exits without external cancellation"

                        Expect.isNone (BackendDiscovery.read directory) "discovery removed after shutdown"
                        use store = Store.openDirectory (Path.Combine(directory, "store")) |> ok
                        let saved = store.Goal session |> ok |> Option.get
                        Expect.equal saved.state Galatea.Core.GoalState.Active "quit does not decide the Goal"
                        Expect.isTrue (store.Controls session |> ok).paused "unfinished work remains suspended")

                testCase "shared client repairs another windows messages after a multi-page disconnect gap"
                <| fun () ->
                    withBackend 2 (fun root directory endpoint _ _ ->
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
                        use writer = client endpoint endpoint.accessKey

                        let mutable connection =
                            HttpClientConnection.Attach(directory, deadline.Token).GetAwaiter().GetResult()

                        let mutable state = ClientState.create root "main"
                        let queries = ResizeArray<ConversationQuery>()

                        let apply event =
                            let next, effects = (ClientTransition.update 120 40) event state
                            state <- next

                            for effect in effects do
                                match effect with
                                | ClientEffect.Send request ->
                                    match request with
                                    | Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
                                        queries.Add query
                                    | _ -> ()

                                    connection.Send(request, deadline.Token).GetAwaiter().GetResult() |> ok
                                | _ -> ()

                        let readUntil predicate =
                            while not (predicate ()) do
                                let packet =
                                    connection.Read(deadline.Token).GetAwaiter().GetResult()
                                    |> Option.defaultWith (fun () -> failtest "subscription ended")
                                    |> ok

                                apply (ClientEvent.Received packet)

                        let hasMessage message =
                            (ClientState.conversation state).items
                            |> Map.exists (fun _ item -> item.kind = ItemKind.User && item.text = message)

                        let submit id text =
                            let _, receipt =
                                post
                                    writer
                                    (JsonSerializer.Serialize(
                                        if id = "first" then
                                            {| kind = "message"
                                               id = id
                                               session = "main"
                                               workdir = root
                                               text = text |}
                                            |> JsonSerializer.SerializeToNode
                                        else
                                            {| kind = "message"
                                               id = id
                                               session = "main"
                                               text = text |}
                                            |> JsonSerializer.SerializeToNode
                                    ))

                            Expect.equal
                                (kind receipt)
                                "accepted"
                                ("writer admission succeeds: " + receipt.GetRawText())

                            receipt.GetProperty("sequence").GetInt64()

                        try
                            submit "first" "message from another window" |> ignore
                            readUntil (fun () -> hasMessage "message from another window")

                            apply (
                                ClientEvent.Act(
                                    ClientAction.SetEditor(
                                        (EditorKey.Message "main"),
                                        Galatea.Terminal.TextEditor("local unsent draft")
                                    )
                                )
                            )

                            apply (ClientEvent.Disconnected "test gap")
                            connection.Close().GetAwaiter().GetResult()

                            let _, paused =
                                post
                                    writer
                                    """{"kind":"control","id":"pause-gap","session":"main","control":"pause"}"""

                            Expect.equal (kind paused) "accepted" "execution paused while messages accumulate"
                            let mutable lastPosition = 0L

                            for index in 1..45 do
                                lastPosition <- submit ("gap-" + string index) ("gap message " + string index)

                            queries.Clear()

                            connection <-
                                HttpClientConnection.Attach(directory, deadline.Token).GetAwaiter().GetResult()

                            apply ClientEvent.Reconnected

                            readUntil (fun () ->
                                [ 1..45 ]
                                |> List.forall (fun index -> hasMessage ("gap message " + string index)))

                            readUntil (fun () ->
                                (ClientState.conversation state).historyThrough
                                |> Option.exists (fun position -> position >= lastPosition))

                            Expect.isTrue
                                (queries |> Seq.exists (fun query -> query.after.IsSome && query.cursor.IsSome))
                                "reconnect reads all missing pages, not only the newest page"

                            Expect.equal
                                state.interaction.editors[(EditorKey.Message "main")].Text
                                "local unsent draft"
                                "another client's input preserves this window's draft"

                            for index in 1..45 do
                                let count =
                                    (ClientState.conversation state).items
                                    |> Map.toList
                                    |> List.filter (fun (_, item) ->
                                        item.kind = ItemKind.User && item.text = "gap message " + string index)
                                    |> List.length

                                Expect.equal count 1 "each missing message appears once"
                        finally
                            connection.Close().GetAwaiter().GetResult())

                testCase "Unicode requests within the HTTP byte limit reach the handler intact"
                <| fun () ->
                    withBackend 2 (fun root _ endpoint _ _ ->
                        use caller = client endpoint endpoint.accessKey
                        let text = String.replicate 180_000 "汉"

                        let raw =
                            "{\"kind\":\"workspace\",\"id\":\"unicode\",\"operation\":\"capture\",\"workdir\":"
                            + JsonSerializer.Serialize root
                            + ",\"text\":\""
                            + text
                            + "\",\"source\":{\"kind\":\"text\",\"id\":\"selection\"}}"

                        Expect.isLessThan
                            (Encoding.UTF8.GetByteCount raw)
                            ClientLimits.maxObjectUtf8Bytes
                            "wire request fits"

                        let status, response = post caller raw
                        Expect.equal status HttpStatusCode.OK "request is accepted"
                        Expect.equal (kind response) "workspace" "capture reached the handler"
                        let captured = response.GetProperty "items"

                        Expect.equal
                            (captured.GetProperty("byte_length").GetInt64())
                            (int64 (Encoding.UTF8.GetByteCount text))
                            "exact text was retained"

                        Expect.isFalse
                            (System.String.IsNullOrEmpty(captured.GetProperty("token").GetString()))
                            "capture token was issued")

                testCase "local clients share identity and durable receipts through long streams and restart"
                <| fun () ->
                    withBackend 2 (fun root directory endpoint server stop ->
                        Expect.equal (Uri endpoint.endpoint).Host "127.0.0.1" "listener is loopback only"
                        use first = client endpoint endpoint.accessKey
                        use second = client endpoint endpoint.accessKey
                        use unknown = client endpoint "unknown"
                        let denied, _ = post unknown """{"kind":"sessions","id":"denied"}"""
                        Expect.equal denied HttpStatusCode.Unauthorized "unknown local key is refused"
                        use eventsA = events first
                        use eventsB = events second
                        use excess = events second
                        Expect.equal excess.StatusCode HttpStatusCode.ServiceUnavailable "event quota is bounded"
                        use streamA = eventsA.Content.ReadAsStream()
                        let readerA = LineReader(streamA, 1_048_576)

                        let _, missing =
                            post first """{"kind":"message","id":"missing","session":"main","text":"hello"}"""

                        Expect.equal (kind missing) "problem" "a new root requires an explicit directory"

                        let message =
                            JsonSerializer.Serialize
                                {| kind = "message"
                                   id = "same-id"
                                   session = "main"
                                   workdir = root
                                   text = "first-reply" |}

                        let _, admitted = post first message
                        let _, repeated = post second message

                        Expect.equal
                            (kind admitted)
                            "accepted"
                            "requests have capacity while all event slots are occupied"

                        Expect.equal
                            (repeated.GetProperty("input").GetString())
                            (admitted.GetProperty("input").GetString())
                            "all local clients share durable identity"

                        let notices = receive readerA (fun item -> kind item = "reply")
                        let host = notices |> List.find (fun item -> kind item = "host")

                        Expect.equal
                            (host.GetProperty("mode").GetString())
                            "shared"
                            "HTTP clients attach to a shared host"

                        Expect.equal
                            (host.GetProperty("instance").GetString())
                            endpoint.instance
                            "mode and snapshots identify the same host"

                        let initial = notices |> List.find (fun item -> kind item = "session")
                        let _, sessions = post second """{"kind":"sessions","id":"list"}"""
                        let entries = sessions.GetProperty("items").GetProperty("entries")
                        Expect.equal (entries.GetArrayLength()) 1 "all clients see the same Session"
                        let snapshot = entries[0]

                        Expect.equal
                            (snapshot.GetProperty("instance").GetString())
                            endpoint.instance
                            "discovery and snapshots identify one instance"

                        Expect.equal
                            (initial.GetProperty("instance").GetString())
                            endpoint.instance
                            "events share the query version namespace"

                        Expect.isGreaterThan
                            (snapshot.GetProperty("revision").GetInt64())
                            (initial.GetProperty("revision").GetInt64())
                            "later observations have later revisions"

                        let _, settings =
                            post second """{"kind":"settings","id":"settings","operation":"get"}"""

                        Expect.equal (kind settings) "settings" "every client has user settings access"

                        let _, paused =
                            post second """{"kind":"control","id":"pause","session":"main","control":"pause"}"""

                        Expect.equal (kind paused) "accepted" "another client can control the same Session"
                        let malformed, _ = post first "{broken"

                        Expect.equal
                            malformed
                            HttpStatusCode.BadRequest
                            "malformed bodies fail at the transport boundary"

                        let spoofed, _ =
                            post
                                first
                                """{"kind":"message","id":"spoof","session":"main","text":"x","principal":"other"}"""

                        Expect.equal spoofed HttpStatusCode.BadRequest "request text cannot establish identity"
                        use oversized = new TcpClient()
                        oversized.Connect(IPAddress.Loopback, (Uri endpoint.endpoint).Port)
                        use oversizedStream = oversized.GetStream()

                        let headers =
                            sprintf
                                "POST /request HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nAuthorization: Bearer %s\r\nContent-Length: 1048577\r\nConnection: close\r\n\r\n"
                                (Uri endpoint.endpoint).Port
                                endpoint.accessKey

                        oversizedStream.Write(Encoding.ASCII.GetBytes headers)
                        use oversizedReader = new StreamReader(oversizedStream)

                        let status =
                            oversizedReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                            |> Option.ofObj
                            |> Option.get

                        Expect.stringContains status "413" "oversized bodies are rejected before reading their bytes"

                        // A healthy stream outlives the former 25/30-second deadlines.
                        // Heartbeats reclaim the other subscriber's abandoned slot.
                        eventsB.Dispose()
                        Thread.Sleep 31_000
                        use replacement = events second

                        Expect.equal
                            replacement.StatusCode
                            HttpStatusCode.OK
                            "a disconnected idle subscriber releases capacity"

                        let _, resumed =
                            post second """{"kind":"control","id":"resume","session":"main","control":"resume"}"""

                        Expect.equal (kind resumed) "accepted" "controls remain available during streaming"

                        let _, continued =
                            post first """{"kind":"message","id":"continued","session":"main","text":"after-idle"}"""

                        Expect.equal (kind continued) "accepted" "the request path remains available"

                        receive readerA (fun item ->
                            kind item = "reply"
                            && (item.GetProperty("text").GetString() |> Option.ofObj |> Option.defaultValue "")
                                .Contains("after-idle", StringComparison.Ordinal))
                        |> ignore

                        stop.Cancel()

                        server.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                        |> ok
                        |> ignore

                        Expect.isNone (BackendDiscovery.read directory) "shutdown removes only its discovery record"
                        use restartStop = new CancellationTokenSource()
                        let restarted = AgentHost.start directory ignore restartStop.Token

                        try
                            let renewed = ready directory restarted
                            Expect.notEqual renewed.instance endpoint.instance "restart changes the instance"
                            Expect.notEqual renewed.accessKey endpoint.accessKey "restart rotates the key"
                            use stale = client renewed endpoint.accessKey
                            let code, _ = post stale """{"kind":"sessions","id":"old-key"}"""
                            Expect.equal code HttpStatusCode.Unauthorized "a prior instance key is invalid"
                            use current = client renewed renewed.accessKey
                            let _, recovered = post current message

                            Expect.equal
                                (recovered.GetProperty("input").GetString())
                                (admitted.GetProperty("input").GetString())
                                "key rotation preserves request identity"
                        finally
                            restartStop.Cancel()

                            restarted.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                            |> ok
                            |> ignore

                        use store = Store.openDirectory (Path.Combine(directory, "store")) |> ok

                        let sources =
                            store.Sessions()
                            |> ok
                            |> List.collect (fun session -> store.PendingInputs session.id |> ok)
                            |> List.map _.source
                            |> Set.ofList

                        Expect.isTrue
                            (Set.isSubset sources (set [ Galatea.Core.InputSource.User ]))
                            "user records keep one fixed source")

                testCase "slow POST bodies cannot consume event subscription capacity"
                <| fun () ->
                    withBackend 1 (fun _ _ endpoint _ _ ->
                        use caller = client endpoint endpoint.accessKey
                        use slow = new TcpClient()
                        slow.Connect(IPAddress.Loopback, (Uri endpoint.endpoint).Port)
                        use input = slow.GetStream()

                        let headers =
                            sprintf
                                "POST /request HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nAuthorization: Bearer %s\r\nContent-Length: 100\r\n\r\n{"
                                (Uri endpoint.endpoint).Port
                                endpoint.accessKey

                        input.Write(Encoding.ASCII.GetBytes headers)
                        use subscription = events caller

                        Expect.equal
                            subscription.StatusCode
                            HttpStatusCode.OK
                            "events use an independent admission quota"

                        let status, _ = post caller """{"kind":"sessions","id":"busy"}"""
                        Expect.equal status HttpStatusCode.ServiceUnavailable "POST capacity is bounded independently"
                        input.Dispose()
                        slow.Dispose()
                        let until = DateTime.UtcNow.AddSeconds 3.
                        let mutable status = HttpStatusCode.ServiceUnavailable

                        while status = HttpStatusCode.ServiceUnavailable && DateTime.UtcNow < until do
                            Thread.Sleep 10
                            status <- post caller """{"kind":"sessions","id":"available"}""" |> fst

                        Expect.equal status HttpStatusCode.OK "closing a body releases its request slot")

                testCase "synchronous request work does not block event admission"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-http-blocked-" + Guid.NewGuid().ToString("N"))

                    AgentDirectory.initialize directory
                    use entered = new ManualResetEventSlim()
                    use release = new ManualResetEventSlim()
                    use stop = new CancellationTokenSource()

                    try
                        use store = Store.openDirectory (Path.Combine(directory, "store")) |> ok
                        use transport = HttpInput.create directory 1 ignore

                        let handler =
                            { failed = ignore
                              waitForCompletion = fun _ _ -> Task.FromResult(Ok())
                              snapshots = fun () -> []
                              request =
                                fun _ _ ->
                                    entered.Set()

                                    if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                        failtest "request was not released"

                                    QueryResponseFixtures.notification (
                                        "sessions",
                                        "blocked",
                                        JsonSerializer.SerializeToElement {| entries = [||] |}
                                    ) }

                        let running = transport.Run(handler, stop.Token)

                        try
                            let endpoint = BackendDiscovery.read directory |> Option.get
                            use caller = client endpoint endpoint.accessKey

                            use body =
                                new StringContent(
                                    """{"kind":"sessions","id":"blocked"}""",
                                    Encoding.UTF8,
                                    "application/json"
                                )

                            let pending = caller.PostAsync("request", body)

                            Expect.isTrue
                                (entered.Wait(TimeSpan.FromSeconds 2.))
                                "the POST handler is executing synchronous work"

                            use stream =
                                caller
                                    .GetAsync("events", HttpCompletionOption.ResponseHeadersRead)
                                    .WaitAsync(TimeSpan.FromSeconds 2.)
                                    .GetAwaiter()
                                    .GetResult()

                            Expect.equal
                                stream.StatusCode
                                HttpStatusCode.OK
                                "the listener still accepts independent streams"

                            release.Set()
                            use response = pending.GetAwaiter().GetResult()

                            Expect.equal
                                response.StatusCode
                                HttpStatusCode.OK
                                "the held request completes once released"
                        finally
                            release.Set()
                            stop.Cancel()
                            running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                    finally
                        Directory.Delete(directory, true)

                testCase "explicit shutdown closes pooled connections and removes discovery"
                <| fun () ->
                    withBackend 1 (fun _ directory endpoint server stop ->
                        use caller = client endpoint endpoint.accessKey
                        let status, _ = post caller """{"kind":"sessions","id":"ready"}"""
                        Expect.equal status HttpStatusCode.OK "readiness is an ordinary read-only request"

                        Thread.Sleep 1200
                        Expect.isFalse server.IsCompleted "idle owner stays available"
                        stop.Cancel()

                        let result =
                            server.WaitAsync(TimeSpan.FromSeconds 4.).GetAwaiter().GetResult() |> ok

                        Expect.isTrue result "the owner exits after explicit shutdown"

                        Expect.isNone
                            (BackendDiscovery.read directory)
                            "pooled HTTP connections do not prevent explicit shutdown") ] ]
