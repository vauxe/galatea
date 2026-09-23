module Galatea.App.TuiTests

open System
open System.IO
open System.Diagnostics
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Tui
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private session =
    { session = "s"
      selector = "main"
      parent = None
      state = "ready"
      goal = None
      binding =
        { model = "echo"
          reasoning_effort = Some "high"
          workdir = "/tmp"
          tools = []
          read_scope = [ "/tmp" ]
          write_scope = [] }
      balance = Some 100L
      tokens_charged = 3L
      blocked_calls = []
      running_calls = 1
      context =
        { estimated_tokens = Some 20L
          window_tokens = 1000L } }

let private call state attempt sequence =
    { session = "s"
      call = "turn"
      target = "model"
      state = state
      sequence = sequence
      attempt = Some attempt
      arguments = None
      result = None
      problem = None
      retry_at = None }

let tests =
    testList
        "terminal client"
        [ testList
              "unit"
              [ testCase "protocol round trips typed snapshots and correlated messages"
                <| fun _ ->
                    let notifications =
                        [ Notification.Session session
                          Notification.Call(call "running" "a" 1L)
                          Notification.Accepted("id", "s", "i", 1L)
                          Notification.Reply("s", "r", 2L, "中文", Some "turn", Some "a")
                          Notification.Delta("s", "turn", "a", false, "中文")
                          Notification.Problem { id = Some "id"; text = "refused" }
                          Notification.Goal(
                              "s",
                              3L,
                              { revision = 1L
                                state = "active"
                                objective = "task"
                                requirements = []
                                deadline = None
                                reason = ""
                                versions = Map.empty
                                evidence = []
                                waiting_for = [] }
                          ) ]

                    for notification in notifications do
                        let line = Protocol.encode notification
                        Expect.equal (ClientProtocol.decode 65536 line |> ok) notification "same wire meaning"

                    let message =
                        Request.Message
                            { id = "m"
                              session = "main"
                              text = "hello"
                              attachments = []
                              workdir = None }

                    Expect.equal
                        (ClientProtocol.encode message |> Protocol.decode 65536 |> ok)
                        message
                        "omitted optional workdir"

                    Expect.isError (ClientProtocol.decode 4 "{}") "missing kind"
                    Expect.isError (ClientProtocol.decode 65536 "{\"kind\":\"delta\",\"kind\":\"reply\"}") "duplicates"
                testCase "refused creation preserves the requested working directory on retry"
                <| fun _ ->
                    let initial = ClientState.create "/tmp/chosen" "new"
                    let sent, _ = ClientState.update (ClientEvent.Submitted("one", "hello")) initial

                    let refused, _ =
                        ClientState.update
                            (ClientEvent.Received(Notification.Problem { id = Some "one"; text = "capacity" }))
                            sent

                    let _, effects = ClientState.update (ClientEvent.Submitted("two", "hello")) refused

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Message message) -> Some message
                            | _ -> None)

                    Expect.equal
                        request.workdir
                        (Some "/tmp/chosen")
                        "new root retains client directory after rejection"
                testCase
                    "uncreated selectors retain their own directories and new defaults use the invocation directory"
                <| fun _ ->
                    let submit id body state =
                        ClientState.update (ClientEvent.Submitted(id, body)) state

                    let sentMessage effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Message message) -> Some message
                            | _ -> None)

                    let initial = ClientState.create "/tmp/invocation" "initial"
                    let alpha, _ = submit "new-alpha" "/new alpha /tmp/alpha" initial
                    let beta, _ = submit "new-beta" "/new beta /tmp/beta" alpha
                    let back, _ = submit "select-alpha" "/session alpha" beta
                    let alphaPending, alphaEffects = submit "alpha-message" "hello alpha" back

                    Expect.equal
                        (sentMessage alphaEffects).workdir
                        (Some "/tmp/alpha")
                        "switching back to an uncreated selector retains its directory"

                    let betaSelected, _ = submit "select-beta" "/session beta" alphaPending
                    let betaPending, betaEffects = submit "beta-message" "hello beta" betaSelected

                    Expect.equal
                        (sentMessage betaEffects).workdir
                        (Some "/tmp/beta")
                        "the second selector keeps its own directory"

                    let defaultSelected, _ = submit "new-default" "/new default" betaPending
                    let _, defaultEffects = submit "default-message" "hello default" defaultSelected

                    Expect.equal
                        (sentMessage defaultEffects).workdir
                        (Some "/tmp/invocation")
                        "an omitted directory uses the invocation directory"

                    let known, _ =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        selector = "existing"
                                        binding =
                                            { session.binding with
                                                workdir = "/tmp/saved" } }
                            ))
                            defaultSelected

                    let selectedKnown, _ = submit "new-existing" "/new existing /tmp/ignored" known
                    let _, knownEffects = submit "known-message" "hello existing" selectedKnown

                    Expect.isNone (sentMessage knownEffects).workdir "an existing Session keeps its saved binding"
                testCase "creation refusal restores the draft and directory after switching selectors"
                <| fun _ ->
                    let submit id body state =
                        ClientState.update (ClientEvent.Submitted(id, body)) state

                    let initial = ClientState.create "/tmp/invocation" "initial"
                    let alpha, _ = submit "new-alpha" "/new alpha /tmp/alpha" initial
                    let first, _ = submit "first" "first draft" alpha
                    let beta, _ = submit "new-beta" "/new beta /tmp/beta" first
                    let back, _ = submit "select-alpha" "/session alpha" beta
                    let queued, _ = submit "second" "second draft" back

                    let refused, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "first"
                                      text = "creation refused" }
                            ))
                            queued

                    Expect.contains
                        effects
                        (ClientEffect.RestoreDraft("alpha", "first draft\nsecond draft"))
                        "both drafts return to alpha"

                    let _, retryEffects = submit "retry" "first draft\nsecond draft" refused

                    let retried =
                        retryEffects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Message message) -> Some message
                            | _ -> None)

                    Expect.equal retried.session "alpha" "retry stays with alpha"
                    Expect.equal retried.workdir (Some "/tmp/alpha") "retry keeps alpha's directory"
                testCase "messages wait for creation and rejected creation restores all text"
                <| fun _ ->
                    let initial = ClientState.create "/tmp/chosen" "new"
                    let first, _ = ClientState.update (ClientEvent.Submitted("one", "first")) initial

                    let second, effects =
                        ClientState.update (ClientEvent.Submitted("two", "second")) first

                    Expect.isEmpty effects "no dependent request before the receipt"
                    Expect.isFalse (second.known.Contains "new") "sending is not admission"

                    let refused, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "one"
                                      text = "workdir unavailable" }
                            ))
                            second

                    Expect.isTrue
                        (effects |> List.contains (ClientEffect.RestoreDraft("new", "first\nsecond")))
                        "both messages restored"

                    Expect.isEmpty refused.queued "restored messages cannot be sent later accidentally"
                    Expect.equal refused.workdir "/tmp/chosen" "directory is preserved"

                    let accepted, effects =
                        ClientState.update
                            (ClientEvent.Received(Notification.Accepted("one", "session-id", "input-id", 1L)))
                            second

                    let message =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Message message) -> Some message
                            | _ -> None)

                    Expect.equal message.id "two" "queued identity preserved"
                    Expect.equal message.text "second" "queued content preserved"
                    Expect.isNone message.workdir "creation succeeded before omitting workdir"
                    Expect.isTrue (accepted.known.Contains "new") "receipt establishes the selector"
                testCase "disconnect restores every message without an admission receipt"
                <| fun _ ->
                    let submit id body state =
                        ClientState.update (ClientEvent.Submitted(id, body)) state |> fst

                    let newSession = ClientState.create "/tmp" "new"
                    let first = submit "first" "first" newSession
                    let waiting = submit "second" "second" first
                    let selected = submit "select" "/session existing" waiting

                    let known, _ =
                        ClientState.update
                            (ClientEvent.Received(Notification.Session { session with selector = "existing" }))
                            selected

                    let sent = submit "third" "third" known

                    let disconnected, effects =
                        ClientState.update (ClientEvent.Disconnected "socket closed") sent

                    Expect.contains
                        effects
                        (ClientEffect.RestoreDraft("new", "first\nsecond"))
                        "the unconfirmed creation and unsent dependent message return to their editor"

                    Expect.contains
                        effects
                        (ClientEffect.RestoreDraft("existing", "third"))
                        "an unconfirmed message to a known Session also returns"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Print notice -> notice.Contains "Admission of pending messages is unknown"
                             | _ -> false))
                        "a successful socket write is not described as admission"

                    Expect.isEmpty disconnected.queued "no restored message can later send automatically"
                    Expect.isEmpty disconnected.creating "no creation waits on a closed connection"

                    let _, late =
                        ClientState.update
                            (ClientEvent.Received(Notification.Accepted("first", "new-session", "input", 1L)))
                            disconnected

                    Expect.isEmpty late "late receipt cannot send a restored draft"
                testCase "a rejected queued message returns to the editor after creation succeeds"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "new"
                    let first, _ = ClientState.update (ClientEvent.Submitted("first", "first")) initial
                    let second, _ = ClientState.update (ClientEvent.Submitted("second", "second")) first

                    let admitted, _ =
                        ClientState.update (ClientEvent.Received(Notification.Accepted("first", "s", "i", 1L))) second

                    let refused, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "second"
                                      text = "rejected" }
                            ))
                            admitted

                    Expect.contains
                        effects
                        (ClientEffect.RestoreDraft("new", "second"))
                        "the dependent message did not receive an admission receipt"

                    Expect.isEmpty refused.queued "the rejected message is restored exactly once"
                testCase "ended and older attempts cannot repopulate provisional text"
                <| fun _ ->
                    let receive packet state =
                        ClientState.update (ClientEvent.Received packet) state |> fst

                    let initial = ClientState.create "/tmp" "main"

                    let running =
                        initial
                        |> receive (Notification.Call(call "running" "a" 1L))
                        |> receive (Notification.Delta("s", "turn", "a", false, "draft"))

                    Expect.equal running.streams.Count 1 "stream present"

                    let ended =
                        running
                        |> receive (Notification.Call(call "failed" "a" 2L))
                        |> receive (Notification.Delta("s", "turn", "a", false, "late"))

                    Expect.isEmpty ended.streams "late delta ignored"

                    let retry =
                        ended
                        |> receive (Notification.Call(call "running" "b" 3L))
                        |> receive (Notification.Delta("s", "turn", "a", false, "older"))
                        |> receive (Notification.Delta("s", "turn", "b", false, "new"))

                    Expect.equal retry.streams["s", "turn", "b"].text "new" "retry separate"
                    let stale = retry |> receive (Notification.Call(call "failed" "a" 2L))
                    Expect.equal stale retry "older call update ignored"
                testCase "late query answers retain source and cannot switch sessions"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let state, _ =
                        ClientState.update (ClientEvent.Submitted("inspect", "/inspect")) initial

                    let switched, _ =
                        ClientState.update (ClientEvent.Submitted("switch", "/session other")) state

                    use document = JsonDocument.Parse "[]"

                    let answered, effects =
                        ClientState.update
                            (ClientEvent.Received(Notification.Query("recall", "inspect", document.RootElement)))
                            switched

                    Expect.equal answered.selected "other" "selection remains local"
                    Expect.equal effects [ ClientEffect.Print "recall [main]\n[]" ] "old answer attributed"

                    let requested, _ =
                        ClientState.update (ClientEvent.Submitted("cancel", "/cancel")) answered

                    Expect.equal requested.sessions answered.sessions "request does not invent runtime state" ]
          testList
              "integration"
              [ testCase "simultaneous candidates share a host and disconnect preserves admitted work"
                <| fun _ ->
                    if OperatingSystem.IsLinux() then
                        let root =
                            Path.Combine(Path.GetTempPath(), "galatea-tui-open-" + Guid.NewGuid().ToString("N"))

                        Directory.CreateDirectory root |> ignore
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                        try
                            use candidates = new Barrier(2)
                            let mutable launches = 0

                            let start () =
                                let count = Interlocked.Increment(&launches)

                                if count <= 2 then
                                    Expect.isTrue
                                        (candidates.SignalAndWait(TimeSpan.FromSeconds 5., timeout.Token))
                                        "both clients decide to launch before either candidate starts"

                                let info = ProcessStartInfo("dotnet")
                                info.ArgumentList.Add(typeof<HostConfiguration>.Assembly.Location)
                                info.ArgumentList.Add "serve"
                                info.ArgumentList.Add "--idle-exit"
                                info.ArgumentList.Add "--detach"
                                info.Environment["XDG_DATA_HOME"] <- root
                                info.WorkingDirectory <- root
                                info

                            let path = Path.Combine(root, "galatea", "clients.socket")

                            let firstConnection =
                                Task.Run<Connection>(fun () -> Connection.Connect(path, root, start, timeout.Token))

                            let secondConnection =
                                Task.Run<Connection>(fun () -> Connection.Connect(path, root, start, timeout.Token))

                            let connections =
                                Task.WhenAll(firstConnection, secondConnection).GetAwaiter().GetResult()

                            let client, otherClient = connections[0], connections[1]
                            Expect.isGreaterThanOrEqual launches 2 "both initial candidate hosts were launched"

                            File.WriteAllText(Path.Combine(root, "attachment.txt"), "original attachment")

                            let response =
                                TerminalClient.request
                                    client
                                    1024
                                    ("{\"kind\":\"message\",\"id\":\"one\",\"session\":\"main\",\"text\":\"hello\",\"attachments\":[\"attachment.txt\"],\"workdir\":"
                                     + JsonSerializer.Serialize(root)
                                     + "}")
                                    timeout.Token

                            use receipt = JsonDocument.Parse(response.GetAwaiter().GetResult() |> ok)

                            Expect.equal
                                (receipt.RootElement.GetProperty("kind").GetString())
                                "accepted"
                                "durable admission"

                            let ui = ClientState.create root "main"
                            let afterFirst, _ = ClientState.update (ClientEvent.Submitted("first", "hello")) ui

                            let afterFirst, _ =
                                ClientState.update
                                    (ClientEvent.Received(Notification.Accepted("first", "s", "i", 1L)))
                                    afterFirst


                            let _, effects =
                                ClientState.update (ClientEvent.Submitted("two", "again")) afterFirst

                            let message =
                                effects
                                |> List.pick (function
                                    | ClientEffect.Send request -> Some request
                                    | _ -> None)

                            let second =
                                TerminalClient.request client 1024 (ClientProtocol.encode message) timeout.Token

                            use secondReceipt = JsonDocument.Parse(second.GetAwaiter().GetResult() |> ok)

                            Expect.equal
                                (secondReceipt.RootElement.GetProperty("kind").GetString())
                                "accepted"
                                "second message omits creation-only workdir"

                            client.Close().WaitAsync(timeout.Token).GetAwaiter().GetResult()

                            let stillConnected =
                                TerminalClient.request
                                    otherClient
                                    1024
                                    "{\"kind\":\"sessions\",\"id\":\"still-connected\"}"
                                    timeout.Token
                                |> fun work -> work.GetAwaiter().GetResult()
                                |> ok
                                |> ClientProtocol.decode 1_048_576
                                |> ok

                            match stillConnected with
                            | Notification.Query("sessions", "still-connected", _) -> ()
                            | other -> failtestf "Remaining client lost the shared host: %A" other

                            otherClient.Close().WaitAsync(timeout.Token).GetAwaiter().GetResult()
                            let until = DateTime.UtcNow.AddSeconds 5.

                            let mutable released = None

                            while released.IsNone && DateTime.UtcNow < until do
                                released <-
                                    Galatea.Runtime.Store.tryOpenDirectory (Path.Combine(root, "galatea", "store"))
                                    |> ok

                                if released.IsNone then
                                    Thread.Sleep 10

                            use store =
                                released
                                |> Option.defaultWith (fun () -> failtest "idle host did not release its store")

                            Expect.isFalse (File.Exists path) "idle host removed its socket before releasing ownership"

                            Expect.isGreaterThan ((store.Sessions() |> ok).Length) 0 "store survives client exit"
                            File.Delete(Path.Combine(root, "attachment.txt"))
                            let session = store.Sessions() |> ok |> List.exactlyOne

                            let digest =
                                Galatea.Core.ContentDigest.compute
                                    1024L
                                    (Galatea.Core.Utf8.encode "original attachment")
                                |> ok

                            Expect.isTrue
                                (store.CanReadContent(session.id, digest) |> ok)
                                "local client attachment is retained and granted"

                            let reference = store.ContentReference digest |> ok |> Option.get

                            Expect.equal
                                (store.ReadContent(reference, 0L, 1024, 1024) |> ok |> Galatea.Core.Utf8.decode)
                                "original attachment"
                                "host captures bytes before acknowledging"

                            let replies =
                                store.Calls()
                                |> ok
                                |> List.filter (fun (call, _) ->
                                    match call.target with
                                    | Galatea.Core.CallTarget.Reply _ -> true
                                    | _ -> false)

                            Expect.isGreaterThan
                                replies.Length
                                0
                                "admitted messages reached durable replies before child exited"
                        finally
                            Directory.Delete(root, true)
                testCase "local clients refuse oversized serialized input and keep the socket usable"
                <| fun _ ->
                    if not (OperatingSystem.IsWindows()) then
                        let path =
                            Path.Combine(Path.GetTempPath(), "galatea-tui-" + Guid.NewGuid().ToString("N") + ".socket")

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint path)
                        listener.Listen 1
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                        try
                            let connecting =
                                Connection.Connect(
                                    path,
                                    Path.GetTempPath(),
                                    (fun () -> failtest "must connect existing server"),
                                    timeout.Token
                                )

                            use peer = listener.Accept()
                            use stream = new NetworkStream(peer, false)
                            let reader = LineReader(stream, 1024)
                            let hello = reader.Read(timeout.Token).GetAwaiter().GetResult() |> Option.get |> ok

                            let helloId =
                                match Protocol.decode 1024 hello |> ok with
                                | Request.Initialize(id, workdir) ->
                                    Expect.equal workdir (Path.GetTempPath()) "client directory in handshake"
                                    id
                                | other -> failtestf "Unexpected handshake: %A" other

                            stream.Write(
                                Encoding.UTF8.GetBytes("{\"kind\":\"ready\",\"id\":\"" + helloId + "\",\"items\":[]}\n")
                            )

                            let client = connecting.GetAwaiter().GetResult()

                            let oversized =
                                "{\"kind\":\"message\",\"id\":\"oversized\",\"session\":\"main\",\"text\":\""
                                + String('中', 180000)
                                + "\"}"

                            Expect.isLessThan (Encoding.UTF8.GetByteCount oversized) 1_048_576 "raw input fits"

                            let refused =
                                TerminalClient.request client 1_048_576 oversized timeout.Token
                                |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 1.).GetAwaiter().GetResult()
                                |> ok
                                |> ClientProtocol.decode 1_048_576
                                |> ok

                            match refused with
                            | Notification.Problem problem ->
                                Expect.equal problem.id (Some "oversized") "local refusal retains request identity"
                            | other -> failtestf "Expected local refusal, got %A" other

                            let pending =
                                TerminalClient.request
                                    client
                                    1024
                                    "{\"kind\":\"sessions\",\"id\":\"mine\"}"
                                    timeout.Token

                            let line = reader.Read(timeout.Token).GetAwaiter().GetResult() |> Option.get |> ok
                            Expect.equal (Protocol.decode 1024 line |> ok) (Request.Sessions "mine") "request arrived"

                            let bytes =
                                Encoding.UTF8.GetBytes(
                                    "{\"kind\":\"problem\",\"id\":\"other\",\"text\":\"ignore\"}\n{\"kind\":\"sessions\",\"id\":\"mine\",\"items\":[]}\n"
                                )

                            stream.Write bytes
                            let result = pending.GetAwaiter().GetResult() |> ok
                            use document = JsonDocument.Parse result

                            Expect.equal
                                (document.RootElement.GetProperty("id").GetString())
                                "mine"
                                "response correlated"

                            use relayInput =
                                new MemoryStream(
                                    Encoding.UTF8.GetBytes(
                                        oversized + "\n{\"kind\":\"sessions\",\"id\":\"relay-small\"}\n"
                                    )
                                )

                            use relayOutput = new StringWriter()
                            let relaying = LocalClient.relay client relayInput relayOutput timeout.Token

                            let relayed =
                                reader.Read(timeout.Token).GetAwaiter().GetResult() |> Option.get |> ok

                            Expect.equal
                                (Protocol.decode 1024 relayed |> ok)
                                (Request.Sessions "relay-small")
                                "only the small relay request reaches the backend"

                            stream.Write(
                                Encoding.UTF8.GetBytes("{\"kind\":\"sessions\",\"id\":\"relay-small\",\"items\":[]}\n")
                            )

                            relaying.WaitAsync(TimeSpan.FromSeconds 1.).GetAwaiter().GetResult()

                            let notifications =
                                relayOutput.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                |> Array.map (ClientProtocol.decode 1_048_576 >> ok)

                            Expect.equal notifications.Length 2 "relay emits both local refusal and backend response"

                            match notifications[0], notifications[1] with
                            | Notification.Problem problem, Notification.Query("sessions", "relay-small", _) ->
                                Expect.equal problem.id (Some "oversized") "relay correlates local refusal"
                            | other -> failtestf "Unexpected relay output: %A" other

                            client.Close().GetAwaiter().GetResult()
                        finally
                            File.Delete path ] ]
