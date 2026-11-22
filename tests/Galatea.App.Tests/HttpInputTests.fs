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
open Galatea.Tui
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Transport

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

/// A stored model turn reads as `reply`, the event these tests wait for.
let private kind (item: JsonElement) =
    match ClientJson.assistantReply item with
    | Some _ -> "reply"
    | None -> item.GetProperty("kind").GetString() |> nonNull

let private ready directory (server: Task<Result<'a, string>>) =
    task {
        let until = DateTime.UtcNow.AddSeconds 5.

        while (Fixtures.sharedEndpoint directory).IsNone
              && not server.IsCompleted
              && DateTime.UtcNow < until do
            do! System.Threading.Tasks.Task.Delay(5)

        if server.IsCompleted then
            let! awaited1 = server
            awaited1 |> ok |> ignore

        return
            (Fixtures.sharedEndpoint directory)
            |> Option.defaultWith (fun () -> failtest "backend did not publish discovery")
    }

let private withBackend maximum action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-http-" + Guid.NewGuid().ToString("N"))

        let directory = Path.Combine(root, "data")
        Directory.CreateDirectory root |> ignore
        AgentDirectory.initialize directory
        use stop = new CancellationTokenSource()

        let server =
            AgentBackend.standalone
                Composition.services
                directory
                (fun _ -> HttpInput.create directory maximum ignore)
                stop.Token

        return!
            (Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        let! awaited2 = ready directory server
                        return! action root directory (awaited2) server stop
                    })
                (fun () ->
                    task {
                        stop.Cancel()
                        let! awaited3 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                        awaited3 |> ok |> ignore
                        return Directory.Delete(root, true)
                    }))
    }

let private client (endpoint: BackendEndpoint) key =
    let client =
        new HttpClient(BaseAddress = Uri endpoint.endpoint, Timeout = TimeSpan.FromSeconds 10.)

    client.DefaultRequestHeaders.Authorization <- Headers.AuthenticationHeaderValue("Bearer", key)
    client

let private postRaw (client: HttpClient) raw =
    task {
        use body = new StringContent(raw, Encoding.UTF8, "application/json")
        let! awaited4 = client.PostAsync("request", body)
        use response = awaited4
        let! text = response.Content.ReadAsStringAsync()
        return response.StatusCode, text
    }

let private post (client: HttpClient) raw =
    task {
        let! status, text = postRaw client raw

        if text = "" then
            return status, Unchecked.defaultof<JsonElement>
        else
            use document = JsonDocument.Parse text
            return status, document.RootElement.Clone()
    }

let private events (client: HttpClient) =
    task { return! client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead) }

let private receive (reader: BoundedLineReader) predicate =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        let items = ResizeArray<JsonElement>()

        while not (items |> Seq.exists predicate) do
            let! awaited7 = reader.Read(deadline.Token)

            let line =
                awaited7 |> Option.defaultWith (fun () -> failtest "event stream closed") |> ok

            if not (String.IsNullOrWhiteSpace line) then
                use item = JsonDocument.Parse line
                items.Add(item.RootElement.Clone())

        return List.ofSeq items
    }

let tests =
    testList
        "HTTP input"
        [ testList
              "integration"
              [ testCaseTask "handlers outlive the body deadline and stopped handlers never answer as empty success"
                <| fun () ->
                    task {
                        let directory =
                            Path.Combine(Path.GetTempPath(), "galatea-http-deadline-" + Guid.NewGuid().ToString("N"))

                        Directory.CreateDirectory directory |> ignore
                        use stop = new CancellationTokenSource()
                        use entered = new ManualResetEventSlim()

                        try
                            use transport =
                                new HttpInput.HttpTransport(directory, 2, TimeSpan.FromMilliseconds 100., ignore)
                                :> ClientTransport

                            let handlers =
                                { request =
                                    fun request token ->
                                        task {
                                            match Request.id request with
                                            | "slow" ->
                                                do! Task.Delay(TimeSpan.FromMilliseconds 600., token)

                                                return
                                                    QueryResponseFixtures.notification (
                                                        "sessions",
                                                        "slow",
                                                        HostJson.serializeToElement {| entries = [||] |}
                                                    )
                                            | id ->
                                                entered.Set()
                                                do! Task.Delay(Timeout.Infinite, token)
                                                return failtestf "request %s was not cancelled" id
                                        }
                                  failed = ignore
                                  waitForCompletion = fun _ _ -> Task.FromResult(Ok())
                                  snapshots = fun () -> [] }

                            let running = transport.Run(handlers, stop.Token)
                            let endpoint = (Fixtures.sharedEndpoint directory) |> Option.get
                            use caller = client endpoint endpoint.accessKey
                            let! status, response = post caller """{"kind":"sessions","id":"slow"}"""
                            Expect.equal status HttpStatusCode.OK "the handler may run past the body deadline"
                            Expect.equal (kind response) "sessions" "the slow handler's answer arrives"

                            let pending =
                                task {
                                    try
                                        let! answer = postRaw caller """{"kind":"sessions","id":"held"}"""
                                        return Some answer
                                    with :? HttpRequestException ->
                                        return None
                                }

                            let! awaited =
                                Galatea.TestSupport.TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 3.)

                            Expect.isTrue awaited "the held handler is running"
                            stop.Cancel()
                            let! outcome = running.WaitAsync(TimeSpan.FromSeconds 5.)
                            Expect.equal outcome (Ok()) "the shared host stops serving cleanly"

                            match! pending.WaitAsync(TimeSpan.FromSeconds 5.) with
                            | None -> failtest "the stopped request lost its answer"
                            | Some(status, text) ->
                                Expect.equal
                                    status
                                    HttpStatusCode.ServiceUnavailable
                                    "a cancelled handler is not a success"

                                Expect.stringContains text "\"held\"" "a stopped answer keeps its correlation"
                        finally
                            stop.Cancel()
                            Directory.Delete(directory, true)
                    }

                testCaseTask "authorized quit stops the shared host and preserves its Sessions"
                <| fun () ->
                    task {
                        do!
                            withBackend 2 (fun root directory endpoint server _ ->
                                task {
                                    use unauthorized = client endpoint "unknown"
                                    let! denied, _ = post unauthorized """{"kind":"quit_agent","id":"denied"}"""

                                    Expect.equal
                                        denied
                                        HttpStatusCode.Unauthorized
                                        "host shutdown requires existing client authority"

                                    Expect.isFalse server.IsCompleted "unauthorized request cannot stop the host"
                                    use caller = client endpoint endpoint.accessKey

                                    let! _, admitted =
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
                                        admitted.GetProperty("session").GetString() |> Option.ofObj |> Option.get

                                    try
                                        use body =
                                            new StringContent(
                                                """{"kind":"quit_agent","id":"quit"}""",
                                                Encoding.UTF8,
                                                "application/json"
                                            )

                                        let! awaited16 = caller.PostAsync("request", body)
                                        use response = awaited16
                                        response.EnsureSuccessStatusCode() |> ignore
                                        let! awaited17 = response.Content.ReadAsStringAsync()

                                        let quitting =
                                            awaited17
                                            |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes
                                            |> Result.defaultWith (fun detail -> raise (InvalidDataException detail))

                                        Expect.equal
                                            quitting
                                            (Notification.Quitting "quit")
                                            "receipt confirms requested shutdown only"
                                    with
                                    | :? HttpRequestException -> ()
                                    | :? IOException
                                    | :? InvalidDataException -> ()

                                    let! awaited18 = server.WaitAsync(TimeSpan.FromSeconds 8.)
                                    awaited18 |> ok // the shared host exits without external cancellation

                                    Expect.isNone
                                        (Fixtures.sharedEndpoint directory)
                                        "discovery removed after shutdown"

                                    use store = Galatea.Agent.Store.Open(Path.Combine(directory, "agent"))
                                    let saved = store.Session(Galatea.Agent.SessionId session)
                                    Expect.isSome saved "quit keeps the Session"

                                    use _owned =
                                        Galatea.Agent.Ownership.TryClaim(store, saved.Value.root)
                                        |> Option.defaultWith (fun () -> failtest "quit releases execution ownership")

                                    return Expect.isFalse saved.Value.closed "quit does not close the Session"
                                })

                    }

                testCaseTask "shared client repairs another windows messages after a multi-page disconnect gap"
                <| fun () ->
                    task {
                        do!
                            withBackend 2 (fun root directory endpoint _ _ ->
                                task {
                                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
                                    use writer = client endpoint endpoint.accessKey
                                    let! awaited20 = HttpClientConnection.Attach(directory, None, deadline.Token)
                                    let awaited20 = awaited20 |> Result.defaultWith failtest
                                    let mutable connection = awaited20
                                    let mutable state = ClientState.create root "main"
                                    let queries = ResizeArray<ConversationQuery>()

                                    let apply event =
                                        task {
                                            let next, effects = (ClientTransition.update) event state
                                            state <- next

                                            for effect in effects do
                                                match effect with
                                                | ClientEffect.Send request ->
                                                    match request with
                                                    | Request.ReadHistory(_,
                                                                          { view = HistoryReadView.Conversation query }) ->
                                                        queries.Add query
                                                    | _ -> ()

                                                    let! awaited21 = connection.Send(request, deadline.Token)
                                                    awaited21 |> ok
                                                | _ -> ()

                                            return ()
                                        }

                                    let readUntil predicate =
                                        task {
                                            while not (predicate ()) do
                                                let! awaited22 = connection.Read(deadline.Token)

                                                let packet =
                                                    awaited22
                                                    |> Option.defaultWith (fun () -> failtest "subscription ended")
                                                    |> ok

                                                do! apply (ClientEvent.Received packet)

                                            return ()
                                        }

                                    let hasMessage message =
                                        (ClientState.conversation state).items
                                        |> Map.exists (fun _ item ->
                                            (item.kind = ItemKind.User || item.kind = ItemKind.Context)
                                            && item.text = message)

                                    let submit id text =
                                        task {
                                            let! _, receipt =
                                                post
                                                    writer
                                                    (JsonSerializer.Serialize(
                                                        if id = "first" then
                                                            {| kind = "message"
                                                               id = id
                                                               session = "main"
                                                               workdir = root
                                                               text = text |}
                                                            |> HostJson.serializeToNode
                                                        else
                                                            // Context-only input accumulates without starting steps,
                                                            // so history grows by pages while the client is away.
                                                            {| kind = "message"
                                                               id = id
                                                               session = "main"
                                                               text = text
                                                               context_only = true |}
                                                            |> HostJson.serializeToNode
                                                    ))


                                            Expect.equal
                                                (kind receipt)
                                                "accepted"
                                                ("writer admission succeeds: " + receipt.GetRawText())

                                            return receipt.GetProperty("sequence").GetInt64()
                                        }

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! awaited25 = submit "first" "message from another window"
                                                    awaited25 |> ignore

                                                    do! readUntil (fun () -> hasMessage "message from another window")


                                                    do!
                                                        apply (
                                                            ClientEvent.Act(
                                                                ClientAction.SetEditor(
                                                                    (EditorKey.Message "main"),
                                                                    Galatea.Terminal.TextEditor("local unsent draft")
                                                                )
                                                            )
                                                        )

                                                    do! apply (ClientEvent.Disconnected "test gap")
                                                    do! connection.Close()

                                                    let mutable lastPosition = 0L

                                                    for index in 1..45 do
                                                        let! awaited31 =
                                                            submit
                                                                ("gap-" + string index)
                                                                ("gap message " + string index)

                                                        lastPosition <- awaited31

                                                    queries.Clear()

                                                    let! awaited32 =
                                                        HttpClientConnection.Attach(directory, None, deadline.Token)

                                                    connection <- awaited32 |> ok
                                                    do! apply ClientEvent.Reconnected

                                                    do!
                                                        readUntil (fun () ->
                                                            [ 1..45 ]
                                                            |> List.forall (fun index ->
                                                                hasMessage ("gap message " + string index)))


                                                    do!
                                                        readUntil (fun () ->
                                                            (ClientState.conversation state).historyThrough
                                                            |> Option.exists (fun position ->
                                                                position >= lastPosition))


                                                    Expect.isTrue
                                                        (queries
                                                         |> Seq.exists (fun query ->
                                                             query.after.IsSome && query.cursor.IsSome))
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
                                                                (item.kind = ItemKind.User
                                                                 || item.kind = ItemKind.Context)
                                                                && item.text = "gap message " + string index)
                                                            |> List.length

                                                        Expect.equal count 1 "each missing message appears once"

                                                    return ()
                                                })
                                            (fun () -> task { return! connection.Close() }))
                                })

                    }

                testCaseTask "a background host exits after its idle period and stays while a client is attached"
                <| fun () ->
                    task {
                        let root =
                            Path.Combine(Path.GetTempPath(), "galatea-idle-" + Guid.NewGuid().ToString("N"))

                        let directory = Path.Combine(root, "data")
                        Directory.CreateDirectory root |> ignore
                        AgentDirectory.initialize directory
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                        try
                            let server =
                                AgentBackend.start
                                    Composition.services
                                    directory
                                    (Some(TimeSpan.FromMilliseconds 600.))
                                    ignore
                                    stop.Token

                            let! _ = ready directory server
                            let! attached = HttpClientConnection.Attach(directory, None, stop.Token)
                            let connection = attached |> Result.defaultWith failtest
                            do! Task.Delay 1500
                            Expect.isFalse server.IsCompleted "an attached client keeps the host alive"
                            do! connection.Close()
                            let! finished = Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds 10.))
                            Expect.isTrue (obj.ReferenceEquals(finished, server)) "the idle host exits"
                            let! outcome = server
                            Expect.equal outcome (Ok()) "idle exit is an ordinary shutdown"
                            Expect.isFalse (Fixtures.hasSharedHost directory) "idle exit removes discovery"
                        finally
                            stop.Cancel()
                            Directory.Delete(root, true)
                    }

                testCaseTask "Unicode requests within the HTTP byte limit reach the handler intact"
                <| fun () ->
                    task {
                        do!
                            withBackend 2 (fun root _ endpoint _ _ ->
                                task {
                                    use caller = client endpoint endpoint.accessKey
                                    // Three UTF-8 bytes per character, just below the message limit.
                                    let text = String.replicate 21_800 "汉"

                                    let raw =
                                        "{\"kind\":\"message\",\"id\":\"unicode\",\"session\":\"main\",\"workdir\":"
                                        + JsonSerializer.Serialize root
                                        + ",\"text\":\""
                                        + text
                                        + "\"}"

                                    Expect.isLessThan
                                        (int64 (Encoding.UTF8.GetByteCount text))
                                        ClientLimits.maxMessageUtf8Bytes
                                        "message fits"

                                    let! status, response = post caller raw
                                    Expect.equal status HttpStatusCode.OK "request is accepted"
                                    return Expect.equal (kind response) "accepted" "the message reached the handler"
                                })

                    }

                testCaseTask "local clients share identity and durable receipts through long streams and restart"
                <| fun () ->
                    task {
                        do!
                            withBackend 2 (fun root directory endpoint server stop ->
                                task {
                                    Expect.equal (Uri endpoint.endpoint).Host "127.0.0.1" "listener is loopback only"
                                    use first = client endpoint endpoint.accessKey
                                    use second = client endpoint endpoint.accessKey
                                    use unknown = client endpoint "unknown"
                                    let! denied, _ = post unknown """{"kind":"sessions","id":"denied"}"""
                                    Expect.equal denied HttpStatusCode.Unauthorized "unknown local key is refused"
                                    let! awaited41 = events first
                                    use eventsA = awaited41
                                    let! awaited42 = events second
                                    use eventsB = awaited42
                                    let! awaited43 = events second
                                    use excess = awaited43

                                    Expect.equal
                                        excess.StatusCode
                                        HttpStatusCode.ServiceUnavailable
                                        "event quota is bounded"

                                    use streamA = eventsA.Content.ReadAsStream()
                                    let readerA = BoundedLineReader(streamA, 1_048_576)

                                    let! _, missing =
                                        post
                                            first
                                            """{"kind":"message","id":"missing","session":"main","text":"hello"}"""

                                    Expect.equal (kind missing) "problem" "a new root requires an explicit directory"

                                    let message =
                                        JsonSerializer.Serialize
                                            {| kind = "message"
                                               id = "same-id"
                                               session = "main"
                                               workdir = root
                                               text = "first-reply" |}

                                    let! _, admitted = post first message
                                    let! _, repeated = post second message

                                    Expect.equal
                                        (kind admitted)
                                        "accepted"
                                        "requests have capacity while all event slots are occupied"

                                    Expect.equal
                                        (repeated.GetProperty("input").GetString())
                                        (admitted.GetProperty("input").GetString())
                                        "all local clients share durable identity"

                                    let! notices = receive readerA (fun item -> kind item = "reply")

                                    let host =
                                        (notices |> List.find (fun item -> kind item = "host")).GetProperty "host"

                                    Expect.equal
                                        (host.GetProperty("mode").GetProperty("kind").GetString())
                                        "shared"
                                        "HTTP clients attach to a shared host"

                                    Expect.equal
                                        (host.GetProperty("instance").GetString())
                                        endpoint.instance
                                        "mode and snapshots identify the same host"

                                    let initial =
                                        (notices |> List.find (fun item -> kind item = "session")).GetProperty
                                            "snapshot"

                                    let! _, sessions = post second """{"kind":"sessions","id":"list"}"""
                                    let entries = sessions.GetProperty("items").GetProperty("entries")
                                    Expect.equal (entries.GetArrayLength()) 1 "all clients see the same Session"
                                    let snapshot = (entries[0]).GetProperty "snapshot"

                                    Expect.equal
                                        (snapshot.GetProperty("instance").GetString())
                                        endpoint.instance
                                        "discovery and snapshots identify one instance"

                                    Expect.equal
                                        (initial.GetProperty("instance").GetString())
                                        endpoint.instance
                                        "events share the query version namespace"


                                    let! _, settings =
                                        post second """{"kind":"settings","id":"settings","operation":"get"}"""

                                    Expect.equal (kind settings) "settings" "every client has user settings access"

                                    let! _, paused =
                                        post
                                            second
                                            """{"kind":"control","id":"cancel","session":"main","control":"cancel"}"""

                                    Expect.equal (kind paused) "accepted" "another client can control the same Session"
                                    let! malformed, _ = post first "{broken"

                                    Expect.equal
                                        malformed
                                        HttpStatusCode.BadRequest
                                        "malformed bodies fail at the transport boundary"

                                    let! spoofed, _ =
                                        post
                                            first
                                            """{"kind":"message","id":"spoof","session":"main","text":"x","principal":"other"}"""


                                    Expect.equal
                                        spoofed
                                        HttpStatusCode.BadRequest
                                        "request text cannot establish identity"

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
                                    let! awaited53 = oversizedReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                                    let status = awaited53 |> Option.ofObj |> Option.get

                                    Expect.stringContains
                                        status
                                        "413"
                                        "oversized bodies are rejected before reading their bytes"

                                    eventsB.Dispose()
                                    do! System.Threading.Tasks.Task.Delay(31_000)
                                    let! awaited54 = events second
                                    use replacement = awaited54

                                    Expect.equal
                                        replacement.StatusCode
                                        HttpStatusCode.OK
                                        "a disconnected idle subscriber releases capacity"

                                    let! _, resumed =
                                        post
                                            second
                                            """{"kind":"control","id":"cancel-again","session":"main","control":"cancel"}"""

                                    Expect.equal (kind resumed) "accepted" "controls remain available during streaming"

                                    let! _, continued =
                                        post
                                            first
                                            """{"kind":"message","id":"continued","session":"main","text":"after-idle"}"""

                                    Expect.equal (kind continued) "accepted" "the request path remains available"

                                    let! awaited57 =
                                        receive readerA (fun item ->
                                            ClientJson.assistantReply item
                                            |> Option.exists (fun (_, text) ->
                                                text.Contains("after-idle", StringComparison.Ordinal)))

                                    awaited57 |> ignore
                                    stop.Cancel()
                                    let! awaited58 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                    awaited58 |> ok |> ignore

                                    Expect.isNone
                                        (Fixtures.sharedEndpoint directory)
                                        "shutdown removes only its discovery record"

                                    use restartStop = new CancellationTokenSource()

                                    let restarted =
                                        AgentBackend.start Composition.services directory None ignore restartStop.Token

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let! renewed = ready directory restarted

                                                    Expect.notEqual
                                                        renewed.instance
                                                        endpoint.instance
                                                        "restart changes the instance"

                                                    Expect.notEqual
                                                        renewed.accessKey
                                                        endpoint.accessKey
                                                        "restart rotates the key"

                                                    use stale = client renewed endpoint.accessKey

                                                    let! code, _ = post stale """{"kind":"sessions","id":"old-key"}"""


                                                    Expect.equal
                                                        code
                                                        HttpStatusCode.Unauthorized
                                                        "a prior instance key is invalid"

                                                    use current = client renewed renewed.accessKey
                                                    let! _, recovered = post current message

                                                    return
                                                        Expect.equal
                                                            (recovered.GetProperty("input").GetString())
                                                            (admitted.GetProperty("input").GetString())
                                                            "key rotation preserves request identity"
                                                })
                                            (fun () ->
                                                task {
                                                    restartStop.Cancel()
                                                    let! awaited62 = restarted.WaitAsync(TimeSpan.FromSeconds 5.)
                                                    return awaited62 |> ok |> ignore
                                                }))

                                    use store = Galatea.Agent.Store.Open(Path.Combine(directory, "agent"))

                                    let sources =
                                        store.Sessions()
                                        |> List.collect (fun session -> store.Log session.id)
                                        |> List.choose (fun stored ->
                                            match stored.message.body with
                                            | Galatea.Agent.MessageBody.Input(source, _) -> Some source
                                            | _ -> None)
                                        |> Set.ofList

                                    return
                                        Expect.isTrue
                                            (Set.isSubset sources (set [ Galatea.Agent.Source.User ]))
                                            "user records keep one fixed source"
                                })

                    }

                testCaseTask "slow POST bodies cannot consume event subscription capacity"
                <| fun () ->
                    task {
                        do!
                            withBackend 1 (fun _ _ endpoint _ _ ->
                                task {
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
                                    let! awaited64 = events caller
                                    use subscription = awaited64

                                    Expect.equal
                                        subscription.StatusCode
                                        HttpStatusCode.OK
                                        "events use an independent admission quota"

                                    let! status, _ = post caller """{"kind":"sessions","id":"busy"}"""

                                    Expect.equal
                                        status
                                        HttpStatusCode.ServiceUnavailable
                                        "POST capacity is bounded independently"

                                    input.Dispose()
                                    slow.Dispose()
                                    let until = DateTime.UtcNow.AddSeconds 3.
                                    let mutable status = HttpStatusCode.ServiceUnavailable

                                    while status = HttpStatusCode.ServiceUnavailable && DateTime.UtcNow < until do
                                        do! System.Threading.Tasks.Task.Delay(10)
                                        let! awaited66 = post caller """{"kind":"sessions","id":"available"}"""
                                        status <- awaited66 |> fst

                                    return
                                        Expect.equal
                                            status
                                            HttpStatusCode.OK
                                            "closing a body releases its request slot"
                                })

                    }

                testCaseTask "synchronous request work does not block event admission"
                <| fun () ->
                    task {
                        let directory =
                            Path.Combine(Path.GetTempPath(), "galatea-http-blocked-" + Guid.NewGuid().ToString("N"))

                        AgentDirectory.initialize directory
                        use entered = new ManualResetEventSlim()
                        use release = new ManualResetEventSlim()
                        use stop = new CancellationTokenSource()

                        try
                            use _store = Galatea.Agent.Store.Open(Path.Combine(directory, "agent"))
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

                                        Task.FromResult(
                                            QueryResponseFixtures.notification (
                                                "sessions",
                                                "blocked",
                                                HostJson.serializeToElement {| entries = [||] |}
                                            )
                                        ) }

                            let running = transport.Run(handler, stop.Token)

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let endpoint = (Fixtures.sharedEndpoint directory) |> Option.get
                                            use caller = client endpoint endpoint.accessKey

                                            use body =
                                                new StringContent(
                                                    """{"kind":"sessions","id":"blocked"}""",
                                                    Encoding.UTF8,
                                                    "application/json"
                                                )

                                            let pending = caller.PostAsync("request", body)

                                            let! awaited5 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    entered.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited5) "the POST handler is executing synchronous work"

                                            let! awaited68 =
                                                caller
                                                    .GetAsync("events", HttpCompletionOption.ResponseHeadersRead)
                                                    .WaitAsync(TimeSpan.FromSeconds 2.)

                                            use stream = awaited68

                                            Expect.equal
                                                stream.StatusCode
                                                HttpStatusCode.OK
                                                "the listener still accepts independent streams"

                                            release.Set()
                                            let! awaited69 = pending
                                            use response = awaited69

                                            return
                                                Expect.equal
                                                    response.StatusCode
                                                    HttpStatusCode.OK
                                                    "the held request completes once released"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            stop.Cancel()
                                            let! outcome = running.WaitAsync(TimeSpan.FromSeconds 5.)
                                            Expect.equal outcome (Ok()) "the shared host stops serving cleanly"
                                        }))
                        finally
                            Directory.Delete(directory, true)
                    }

                testCaseTask "an abruptly closed event stream leaves the accept loop available"
                <| fun () ->
                    withBackend 1 (fun _ _ endpoint _ _ ->
                        task {
                            let uri = Uri endpoint.endpoint
                            use disconnect = new TcpClient()
                            do! disconnect.ConnectAsync(uri.Host, uri.Port)
                            use stream = disconnect.GetStream()

                            let request =
                                Encoding.ASCII.GetBytes(
                                    $"GET /events HTTP/1.1\r\nHost: %s{uri.Authority}\r\nAuthorization: Bearer %s{endpoint.accessKey}\r\n\r\n"
                                )

                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            do! stream.WriteAsync(request.AsMemory(), deadline.Token)
                            let buffer = Array.zeroCreate<byte> 1024
                            let! count = stream.ReadAsync(buffer.AsMemory(), deadline.Token)
                            Expect.isGreaterThan count 0 "the event stream opened"
                            disconnect.Client.LingerState <- LingerOption(true, 0)
                            disconnect.Close()

                            use caller = client endpoint endpoint.accessKey

                            let! status, reply = post caller """{"kind":"sessions","id":"after-disconnect"}"""
                            Expect.equal status HttpStatusCode.OK "the shared accept loop still answers"

                            Expect.equal
                                (reply.GetProperty("id").GetString())
                                "after-disconnect"
                                "the next request was served"
                        })

                testCaseTask "explicit shutdown closes pooled connections and removes discovery"
                <| fun () ->
                    task {
                        do!
                            withBackend 1 (fun _ directory endpoint server stop ->
                                task {
                                    use caller = client endpoint endpoint.accessKey
                                    let! status, _ = post caller """{"kind":"sessions","id":"ready"}"""
                                    Expect.equal status HttpStatusCode.OK "readiness is an ordinary read-only request"
                                    do! System.Threading.Tasks.Task.Delay(1200)
                                    Expect.isFalse server.IsCompleted "idle owner stays available"
                                    stop.Cancel()
                                    let! awaited72 = server.WaitAsync(TimeSpan.FromSeconds 4.)
                                    awaited72 |> ok // the owner exits after explicit shutdown

                                    return
                                        Expect.isNone
                                            (Fixtures.sharedEndpoint directory)
                                            "pooled HTTP connections do not prevent explicit shutdown"
                                })

                    } ] ]
