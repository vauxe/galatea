module Galatea.App.ClientTransportTests

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-clients-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private kind (item: JsonElement) = item.GetProperty("kind").GetString()

let private requestId (item: JsonElement) =
    match item.TryGetProperty "id" with
    | true, value -> value.GetString() |> Option.ofObj
    | _ -> None

let private connect path =
    let socket =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    socket.Connect(UnixDomainSocketEndPoint path)
    new NetworkStream(socket, true)

let private send (stream: Stream) text =
    stream.Write(Encoding.UTF8.GetBytes(text + "\n"))
    stream.Flush()

let private receive (reader: LineReader) until =
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
    let items = ResizeArray<JsonElement>()

    while not (until (Seq.toList items)) do
        let line =
            reader.Read(timeout.Token).GetAwaiter().GetResult()
            |> Option.defaultWith (fun () -> failtest "connection ended")
            |> ok

        use document = JsonDocument.Parse line
        items.Add(document.RootElement.Clone())

    Seq.toList items

let private saw kindValue items =
    items |> List.exists (fun item -> kind item = kindValue)

let private query id items =
    items
    |> List.exists (fun item -> kind item = "sessions" && requestId item = Some id)

let private waitSocket (server: Task<Result<unit, string>>) path =
    let until = DateTime.UtcNow.AddSeconds 5.

    while not (File.Exists path) && not server.IsCompleted && DateTime.UtcNow < until do
        Thread.Sleep 5

    if server.IsCompleted then
        server.GetAwaiter().GetResult() |> ok

    Expect.isTrue (File.Exists path) "server became available"

let tests =
    testList
        "client transports"
        [ testList
              "unit"
              [ testCase "a blocked writer cannot hold execution producers or grow its output queue"
                <| fun () ->
                    let entered =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let blocked =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use output =
                        { new TextWriter() with
                            member _.Encoding = Encoding.UTF8

                            member _.WriteLineAsync(_: ReadOnlyMemory<char>, cancellation: CancellationToken) =
                                entered.TrySetResult() |> ignore
                                blocked.Task.WaitAsync(cancellation) }

                    let mutable closed = 0

                    use writer =
                        new ClientOutput(
                            output,
                            1024L,
                            (fun () -> Interlocked.Increment(&closed) |> ignore),
                            CancellationToken.None
                        )

                    let notification =
                        Notification.Problem
                            { id = None
                              text = String.replicate 700 "x" }

                    writer.Send notification
                    entered.Task.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()
                    writer.Send notification
                    Expect.equal closed 1 "in-flight bytes count against the bounded queue"
                    Expect.isTrue writer.Cancellation.IsCancellationRequested "blocked connection is disconnected"
                    writer.Complete().WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult() ]
          testList
              "integration"
              [ testCase "serve shares local Sessions but routes receipts and queries to their own connection"
                <| fun () ->
                    temporary (fun root ->
                        if not Socket.OSSupportsUnixDomainSockets then
                            skiptest "Unix domain sockets unavailable"

                        let directory = Path.Combine(root, "data")
                        let path = Path.Combine(directory, "clients.socket")
                        use stop = new CancellationTokenSource()
                        let server = AgentHost.serve directory stop.Token

                        try
                            waitSocket server path

                            if not (OperatingSystem.IsWindows()) then
                                Expect.equal
                                    (File.GetUnixFileMode path)
                                    (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                    "socket is owner-only"

                            let message =
                                "{\"kind\":\"message\",\"id\":\"message-one\",\"session\":\"main\",\"text\":\"hello from A\",\"workdir\":"
                                + JsonSerializer.Serialize(root)
                                + "}"

                            let accepted =
                                use first = connect path
                                use second = connect path
                                let readerA = LineReader(first, 16_777_216)
                                let readerB = LineReader(second, 16_777_216)
                                send first message

                                let receivedA =
                                    receive readerA (fun items -> saw "accepted" items && saw "reply" items)

                                let accepted = receivedA |> List.find (fun item -> kind item = "accepted")
                                send second """{"kind":"sessions","id":"query-b"}"""

                                let receivedB =
                                    receive readerB (fun items -> query "query-b" items && saw "reply" items)

                                Expect.isFalse
                                    (receivedB |> List.exists (fun item -> kind item = "accepted"))
                                    "A's receipt is private to A"

                                send first """{"kind":"sessions","id":"query-a"}"""
                                let restA = receive readerA (query "query-a")

                                Expect.isFalse
                                    (restA |> List.exists (fun item -> requestId item = Some "query-b"))
                                    "B's query response is private to B"

                                Expect.isError
                                    (Store.openDirectory (Path.Combine(directory, "store")))
                                    "serve keeps sole store ownership"

                                Expect.isTrue
                                    (File.Exists path)
                                    "failed second ownership does not disturb the listener"

                                accepted

                            Expect.isFalse server.IsCompleted "disconnecting all clients does not stop serve"
                            use reopened = connect path
                            let reader = LineReader(reopened, 16_777_216)
                            let initial = receive reader (saw "session")

                            Expect.equal
                                ((initial |> List.find (fun item -> kind item = "session"))
                                    .GetProperty("selector")
                                    .GetString())
                                "main"
                                "reconnect sends a saved Session snapshot"

                            send reopened message
                            send reopened """{"kind":"sessions","id":"after-redelivery"}"""
                            let repeated = receive reader (query "after-redelivery")
                            let receipt = repeated |> List.find (fun item -> kind item = "accepted")

                            Expect.equal
                                (receipt.GetRawText())
                                (accepted.GetRawText())
                                "redelivery returns the same durable receipt"

                            Expect.isFalse
                                (repeated |> List.exists (fun item -> kind item = "reply"))
                                "reconnect does not rerun completed input"
                        finally
                            stop.Cancel()
                            server.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ok

                        Expect.isFalse (File.Exists path) "normal shutdown removes its own socket")
                testCase "serve refuses a regular file at the socket path without removing it"
                <| fun () ->
                    temporary (fun root ->
                        if not Socket.OSSupportsUnixDomainSockets then
                            skiptest "Unix domain sockets unavailable"

                        let directory = Path.Combine(root, "data")
                        AgentDirectory.initialize directory
                        let path = Path.Combine(directory, "clients.socket")
                        File.WriteAllText(path, "")
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                        Expect.isError
                            (AgentHost.serve directory timeout.Token
                             |> fun task -> task.GetAwaiter().GetResult())
                            "ordinary file is not treated as a stale socket"

                        Expect.isTrue (File.Exists path) "original file is preserved") ] ]
