module Galatea.App.MultiClientInteractionTests

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.TerminalInteractionTests
open Galatea.Protocol
open Galatea.Tui

let private readRequest (reader: StreamReader) (cancellation: CancellationToken) =
    let line =
        reader.ReadLineAsync(cancellation).GetAwaiter().GetResult()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> failtest "Client connection closed before request.")

    match Protocol.decode 1_048_576 line with
    | Ok request -> request
    | Error problem -> failtestf "Invalid client request: %A" problem

let private send (writer: StreamWriter) notification (cancellation: CancellationToken) =
    writer.WriteLineAsync((Protocol.encode notification).AsMemory(), cancellation).GetAwaiter().GetResult()
    writer.FlushAsync(cancellation).GetAwaiter().GetResult()

let private query writer kind id (json: string) cancellation =
    use document = JsonDocument.Parse json
    send writer (Notification.Query(kind, id, document.RootElement)) cancellation

let private settings =
    """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"}}"""

let private readMessage reader writer cancellation =
    let rec next () =
        match readRequest reader cancellation with
        | Request.Message message when not message.context_only -> message
        | Request.Settings(id, body) when ClientJson.text "operation" body = "get" ->
            query writer "settings" id settings cancellation
            next ()
        | Request.Recall(id, _) ->
            query writer "recall" id """{"entries":[],"cursor":null}""" cancellation
            next ()
        | request -> failtestf "Expected a message, got %A" request

    next ()

let private occurrenceCount (needle: string) (value: string) =
    let mutable count = 0
    let mutable start = 0

    while start < value.Length do
        let found = value.IndexOf(needle, start, StringComparison.Ordinal)

        if found < 0 then
            start <- value.Length
        else
            count <- count + 1
            start <- found + needle.Length

    count

let private expectNoAutomaticMessage (socket: Socket) reader writer cancellation =
    let until = DateTime.UtcNow.AddMilliseconds 600.

    while DateTime.UtcNow < until do
        if socket.Poll(50_000, SelectMode.SelectRead) then
            match readRequest reader cancellation with
            | Request.Settings(id, body) when ClientJson.text "operation" body = "get" ->
                query writer "settings" id settings cancellation
            | Request.Recall(id, _) -> query writer "recall" id """{"entries":[],"cursor":null}""" cancellation
            | Request.Message message -> failtestf "Message %s was replayed without user action." message.id
            | request -> failtestf "Unexpected reconnect request: %A" request

let private waitFor (presentation: TestPresentation) (expected: string) (cancellation: CancellationToken) =
    let mutable lastScreen = presentation.Screen

    while not (presentation.ScreenContains expected) do
        let current = presentation.Screen

        if not (String.IsNullOrWhiteSpace current) then
            lastScreen <- current

        if cancellation.IsCancellationRequested then
            failtestf "Timed out waiting for '%s'. Last active screen: %s" expected lastScreen

        Task.Delay(20).GetAwaiter().GetResult()

let tests =
    testList
        "multi-client terminal interaction"
        [ testList
              "integration"
              [ testCase "two clients keep separate drafts and one exit leaves the other usable"
                <| fun _ ->
                    if OperatingSystem.IsLinux() then
                        let path =
                            Path.Combine(
                                Path.GetTempPath(),
                                "galatea-two-clients-" + Guid.NewGuid().ToString("N") + ".socket"
                            )

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint path)
                        listener.Listen 2
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                        try
                            let connect () =
                                Connection.Connect(
                                    path,
                                    Path.GetTempPath(),
                                    (fun () -> failtest "No host launch expected."),
                                    cancellation.Token
                                )

                            let firstConnecting = connect ()
                            use firstPeer = listener.Accept()
                            use firstStream = new NetworkStream(firstPeer, false)
                            use firstReader = new StreamReader(firstStream, Encoding.UTF8, false, 4096, true)
                            use firstWriter = new StreamWriter(firstStream, new UTF8Encoding(false), 4096, true)
                            firstWriter.AutoFlush <- true
                            let firstInitialize = readRequest firstReader cancellation.Token

                            send
                                firstWriter
                                (Notification.Query("ready", Request.id firstInitialize, ClientJson.empty))
                                cancellation.Token

                            let firstConnection = firstConnecting.GetAwaiter().GetResult()

                            let secondConnecting = connect ()
                            use secondPeer = listener.Accept()
                            use secondStream = new NetworkStream(secondPeer, false)
                            use secondReader = new StreamReader(secondStream, Encoding.UTF8, false, 4096, true)

                            use secondWriter =
                                new StreamWriter(secondStream, new UTF8Encoding(false), 4096, true)

                            secondWriter.AutoFlush <- true
                            let secondInitialize = readRequest secondReader cancellation.Token

                            send
                                secondWriter
                                (Notification.Query("ready", Request.id secondInitialize, ClientJson.empty))
                                cancellation.Token

                            let secondConnection = secondConnecting.GetAwaiter().GetResult()

                            let first = TestPresentation()
                            let second = TestPresentation()


                            let firstRunning =
                                TerminalClient.runWith
                                    first.Device
                                    first.Attach
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "shared"
                                    firstConnection
                                    cancellation.Token

                            let secondRunning =
                                TerminalClient.runWith
                                    second.Device
                                    second.Attach
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "shared"
                                    secondConnection
                                    cancellation.Token

                            first.WaitFor("Describe what you want to do.", cancellation.Token).GetAwaiter().GetResult()
                            second.WaitFor("Describe what you want to do.", cancellation.Token).GetAwaiter().GetResult()
                            first.Push("alpha-private-draft")
                            second.Push("beta-private-draft")
                            first.WaitFor("alpha-private-draft", cancellation.Token).GetAwaiter().GetResult()
                            second.WaitFor("beta-private-draft", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (first.ScreenContains "beta-private-draft")
                                "first composer keeps its own draft"

                            Expect.isFalse
                                (second.ScreenContains "alpha-private-draft")
                                "second composer keeps its own draft"

                            first.Push("\r")
                            let firstMessage = readMessage firstReader firstWriter cancellation.Token

                            Expect.equal
                                firstMessage.text
                                "alpha-private-draft"
                                "first client submits only its own draft"

                            Expect.equal firstMessage.session (Some "shared") "the clients use the same selector"

                            Expect.isTrue
                                (second.ScreenContains "beta-private-draft")
                                "other draft survives first submission"

                            send
                                firstWriter
                                (Notification.Accepted(firstMessage.id, "shared-session", "first-input", 1L))
                                cancellation.Token

                            let snapshot =
                                { session = "shared-session"
                                  selector = "shared"
                                  title = None
                                  preview = "shared"
                                  parent = None
                                  state = "running"
                                  goal = None
                                  binding =
                                    { model = "echo"
                                      reasoning_effort = None
                                      workdir = Path.GetTempPath()
                                      tools = []
                                      read_scope = []
                                      write_scope = [] }
                                  budget_owner = "shared-session"
                                  budget_limit = None
                                  balance = None
                                  tokens_charged = 0L
                                  blocked_calls = []
                                  running_calls = 1
                                  context =
                                    { estimated_tokens = None
                                      window_tokens = 10000L } }

                            for writer in [ firstWriter; secondWriter ] do
                                send writer (Notification.Session snapshot) cancellation.Token

                                send
                                    writer
                                    (Notification.Delta("shared-session", "turn-1", "attempt-1", false, "shared stream"))
                                    cancellation.Token

                            first.WaitFor("shared stream", cancellation.Token).GetAwaiter().GetResult()
                            second.WaitFor("shared stream", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (second.ScreenContains "beta-private-draft")
                                "streaming preserves other client's draft"

                            for writer in [ firstWriter; secondWriter ] do
                                let reply =
                                    Notification.Reply(
                                        "shared-session",
                                        "reply-call",
                                        2L,
                                        "confirmed reply",
                                        Some "turn-1",
                                        Some "attempt-1"
                                    )

                                send writer reply cancellation.Token
                                send writer reply cancellation.Token

                            first.WaitFor("confirmed reply", cancellation.Token).GetAwaiter().GetResult()
                            second.WaitFor("confirmed reply", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                (occurrenceCount "confirmed reply" first.Screen)
                                1
                                "first screen has one confirmed reply"

                            Expect.equal
                                (occurrenceCount "confirmed reply" second.Screen)
                                1
                                "second screen has one confirmed reply"

                            Expect.isFalse
                                (first.ScreenContains "shared stream")
                                "confirmed text replaces first provisional stream"

                            Expect.isFalse
                                (second.ScreenContains "shared stream")
                                "confirmed text replaces second provisional stream"

                            first.Push("\u0004")
                            firstRunning.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                            Expect.isFalse secondRunning.IsCompleted "second terminal remains open"
                            Expect.isTrue (second.ScreenContains "beta-private-draft") "second draft survives peer exit"
                            second.Push("\r")
                            let secondMessage = readMessage secondReader secondWriter cancellation.Token
                            Expect.equal secondMessage.text "beta-private-draft" "remaining client can send its draft"

                            Expect.equal
                                secondMessage.session_id
                                (Some "shared-session")
                                "remaining client targets existing Session"

                            send
                                secondWriter
                                (Notification.Accepted(secondMessage.id, "shared-session", "second-input", 3L))
                                cancellation.Token

                            second.Push("\u0004")
                            secondRunning.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        finally
                            if File.Exists path then
                                File.Delete path
                testCase "unconfirmed admission keeps its draft and requires an explicit retry after reconnect"
                <| fun _ ->
                    if OperatingSystem.IsLinux() then
                        let path =
                            Path.Combine(
                                Path.GetTempPath(),
                                "galatea-reconnect-" + Guid.NewGuid().ToString("N") + ".socket"
                            )

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint path)
                        listener.Listen 2
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                        try
                            let connecting =
                                Connection.Connect(
                                    path,
                                    Path.GetTempPath(),
                                    (fun () -> failtest "No host launch expected."),
                                    cancellation.Token
                                )

                            use firstPeer =
                                listener.AcceptAsync(cancellation.Token).AsTask().GetAwaiter().GetResult()

                            use firstStream = new NetworkStream(firstPeer, false)
                            use firstReader = new StreamReader(firstStream, Encoding.UTF8, false, 4096, true)
                            use firstWriter = new StreamWriter(firstStream, new UTF8Encoding(false), 4096, true)
                            firstWriter.AutoFlush <- true
                            let firstInitialize = readRequest firstReader cancellation.Token

                            send
                                firstWriter
                                (Notification.Query("ready", Request.id firstInitialize, ClientJson.empty))
                                cancellation.Token

                            let presentation = TestPresentation()


                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attach
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "reconnect"
                                    (connecting.GetAwaiter().GetResult())
                                    cancellation.Token

                            try
                                waitFor presentation "Describe what you want to do." cancellation.Token
                                presentation.Push("uncertain-payload\r")
                                let original = readMessage firstReader firstWriter cancellation.Token
                                Expect.equal original.text "uncertain-payload" "first peer receives the submitted text"
                                firstPeer.Shutdown SocketShutdown.Both
                                firstStream.Dispose()
                                firstPeer.Dispose()

                                waitFor presentation "Disconnected" cancellation.Token
                                presentation.TabToMetric("footer.details", cancellation.Token)
                                presentation.Push("\r")
                                waitFor presentation "Pending admission is unknown" cancellation.Token
                                presentation.Push("\u001b")

                                presentation
                                    .WaitForAbsent("Copy full notice", cancellation.Token)
                                    .GetAwaiter()
                                    .GetResult()

                                Expect.equal
                                    (presentation.FocusedNode |> Option.map _.MetricName)
                                    (Some "footer.details")
                                    "closing notice returns to its invoking control"

                                while occurrenceCount "uncertain-payload" presentation.Screen < 2 do
                                    cancellation.Token.ThrowIfCancellationRequested()
                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                                Expect.isFalse running.IsCompleted "terminal stays active after backend disconnect"
                                presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u001b[H")
                                presentation.WaitForEditorCursor(0, cancellation.Token)
                                presentation.Push("/")
                                presentation.WaitForEditorCursor(1, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedRegion
                                    (Some "composer")
                                    "completion stays in the editor"

                                presentation.Push("reconnect")
                                waitFor presentation "/reconnect —" cancellation.Token
                                presentation.Push("\r")

                                use secondPeer =
                                    listener.AcceptAsync(cancellation.Token).AsTask().GetAwaiter().GetResult()

                                use secondStream = new NetworkStream(secondPeer, false)
                                use secondReader = new StreamReader(secondStream, Encoding.UTF8, false, 4096, true)

                                use secondWriter =
                                    new StreamWriter(secondStream, new UTF8Encoding(false), 4096, true)

                                secondWriter.AutoFlush <- true
                                let secondInitialize = readRequest secondReader cancellation.Token

                                send
                                    secondWriter
                                    (Notification.Query("ready", Request.id secondInitialize, ClientJson.empty))
                                    cancellation.Token

                                expectNoAutomaticMessage secondPeer secondReader secondWriter cancellation.Token

                                Expect.isTrue
                                    (presentation.ScreenContains "uncertain-payload")
                                    "reconnect retains the pending text"

                                presentation.TabToMetric("composer", cancellation.Token)
                                presentation.Push("\u001b[H")
                                presentation.WaitForEditorCursor(0, cancellation.Token)
                                presentation.Push("/retry admission")
                                waitFor presentation "/retry admission · uncertain-payload" cancellation.Token
                                presentation.Push("\r")
                                let retried = readMessage secondReader secondWriter cancellation.Token
                                Expect.equal retried.id original.id "explicit retry reuses the request identity"
                                Expect.equal retried.text original.text "explicit retry preserves the original text"

                                // Ordered writes may reach the peer before the next terminal frame.
                                presentation.WaitForEditorCursor(0, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("uncertain-payload", 0))
                                    "retry command leaves the original pending draft intact"
                            finally
                                cancellation.Cancel()

                                try
                                    running.GetAwaiter().GetResult()
                                with :? OperationCanceledException ->
                                    ()
                        finally
                            if File.Exists path then
                                File.Delete path ] ]
