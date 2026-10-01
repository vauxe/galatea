module Galatea.App.HttpInputTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private kind (item: JsonElement) = item.GetProperty("kind").GetString()

let tests =
    testList
        "HTTP input"
        [ testList
              "integration"
              [ testCase "authenticated HTTP identities isolate admission history controls and live replies"
                <| fun () ->
                    if not Socket.OSSupportsUnixDomainSockets then
                        skiptest "Unix sockets unavailable"

                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-http-input-" + Guid.NewGuid().ToString("N"))

                    let directory = Path.Combine(root, "data")
                    Directory.CreateDirectory root |> ignore
                    AgentDirectory.initialize directory
                    use port = new TcpListener(IPAddress.Loopback, 0)
                    port.Start()

                    let address =
                        sprintf "http://127.0.0.1:%d/" ((port.LocalEndpoint :?> IPEndPoint).Port)

                    port.Stop()
                    let suffix = Guid.NewGuid().ToString("N")
                    let aliceEnv, bobEnv = "GALATEA_HTTP_A_" + suffix, "GALATEA_HTTP_B_" + suffix
                    Environment.SetEnvironmentVariable(aliceEnv, "alice-" + suffix)
                    Environment.SetEnvironmentVariable(bobEnv, "bob-" + suffix)
                    let path = Path.Combine(directory, "config.json")

                    let configuration =
                        JsonNode.Parse(File.ReadAllText path) |> Option.ofObj |> Option.get

                    configuration["inputs"] <-
                        JsonSerializer.SerializeToNode
                            {| http =
                                {| listen = address
                                   principals = Map.ofList [ "alice", aliceEnv; "bob", bobEnv ] |} |}

                    File.WriteAllText(path, configuration.ToJsonString())
                    let project = Path.Combine(directory, ".galatea")
                    Directory.CreateDirectory project |> ignore
                    File.WriteAllText(Path.Combine(project, "config.json"), "{invalid project configuration")
                    use stop = new CancellationTokenSource()
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                    let server = AgentHost.serve directory stop.Token

                    let client token =
                        let value = new HttpClient(BaseAddress = Uri address)
                        value.DefaultRequestHeaders.Authorization <- Headers.AuthenticationHeaderValue("Bearer", token)
                        value

                    use alice = client ("alice-" + suffix)
                    use bob = client ("bob-" + suffix)
                    use unknown = client "unknown"

                    let post (client: HttpClient) raw =
                        use body = new StringContent(raw, Encoding.UTF8, "application/json")

                        use response =
                            client.PostAsync("request", body, deadline.Token).GetAwaiter().GetResult()

                        let text =
                            response.Content.ReadAsStringAsync(deadline.Token).GetAwaiter().GetResult()

                        use document = JsonDocument.Parse text
                        response.StatusCode, document.RootElement.Clone()

                    try
                        let until = DateTime.UtcNow.AddSeconds 5.

                        while not (File.Exists(Path.Combine(directory, "clients.socket")))
                              && not server.IsCompleted
                              && DateTime.UtcNow < until do
                            Thread.Sleep 5

                        if server.IsCompleted then
                            server.GetAwaiter().GetResult() |> ok

                        let code, _ = post unknown """{"kind":"sessions","id":"denied"}"""
                        Expect.equal code HttpStatusCode.Unauthorized "unknown token rejected"

                        use eventsA =
                            alice
                                .GetAsync("events", HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                                .GetAwaiter()
                                .GetResult()

                        use eventsB =
                            bob
                                .GetAsync("events", HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                                .GetAwaiter()
                                .GetResult()

                        use streamA = eventsA.Content.ReadAsStream()
                        use streamB = eventsB.Content.ReadAsStream()

                        let readerA, readerB =
                            LineReader(streamA, 8_388_608), LineReader(streamB, 8_388_608)

                        let message text =
                            JsonSerializer.Serialize
                                {| kind = "message"
                                   id = "same-id"
                                   session = "main"
                                   text = text |}

                        let _, receiptA = post alice (message "alice-only")
                        let _, receiptB = post bob (message "bob-only")

                        Expect.equal
                            (kind receiptA, kind receiptB)
                            ("accepted", "accepted")
                            "identity is scoped by principal"

                        let sessionA =
                            receiptA.GetProperty("session").GetString() |> Option.ofObj |> Option.get

                        let sessionB =
                            receiptB.GetProperty("session").GetString() |> Option.ofObj |> Option.get

                        Expect.notEqual sessionA sessionB "same selector belongs to different principals"

                        let receive (reader: LineReader) expected (other: string) =
                            let mutable complete = false

                            while not complete do
                                let line = reader.Read(deadline.Token).GetAwaiter().GetResult() |> Option.get |> ok

                                if not (String.IsNullOrWhiteSpace line) then
                                    Expect.isFalse
                                        (line.Contains(other, StringComparison.Ordinal))
                                        "another principal's live content is never delivered"

                                    use item = JsonDocument.Parse line

                                    if kind item.RootElement = "reply" then
                                        Expect.stringContains line expected "reply goes to origin"
                                        complete <- true

                        receive readerA "alice-only" "bob-only"
                        receive readerB "bob-only" "alice-only"
                        let _, repeated = post alice (message "alice-only")

                        Expect.equal
                            (repeated.GetProperty("input").GetString())
                            (receiptA.GetProperty("input").GetString())
                            "redelivery has durable identity"

                        let _, sessions = post bob """{"kind":"sessions","id":"list"}"""

                        Expect.equal
                            (sessions.GetProperty("items").GetProperty("entries").GetArrayLength())
                            1
                            "session list filtered by principal"

                        let _, recall =
                            post
                                bob
                                (JsonSerializer.Serialize
                                    {| kind = "recall"
                                       id = "steal"
                                       session = sessionA
                                       query = "" |})

                        Expect.equal (kind recall) "problem" "foreign recall rejected"

                        let _, control =
                            post
                                bob
                                (JsonSerializer.Serialize
                                    {| kind = "control"
                                       id = "cancel-foreign"
                                       session = sessionA
                                       control = "cancel" |})

                        Expect.equal (kind control) "problem" "HTTP has no operator authority"

                        let _, attachment =
                            post
                                alice
                                """{"kind":"message","id":"file","session":"main","text":"read","attachments":["/etc/passwd"]}"""

                        Expect.equal (kind attachment) "problem" "remote input cannot name local attachment files"

                        let _, spoof =
                            post
                                alice
                                """{"kind":"message","id":"spoof","session":"main","text":"read","principal":"operator"}"""

                        Expect.equal (kind spoof) "problem" "payload cannot establish identity"
                        use oversized = new TcpClient()
                        oversized.Connect(IPAddress.Loopback, (Uri address).Port)
                        use oversizedStream = oversized.GetStream()

                        let headers =
                            sprintf
                                "POST /request HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nAuthorization: Bearer alice-%s\r\nContent-Length: 1048577\r\nConnection: close\r\n\r\n"
                                (Uri address).Port
                                suffix

                        oversizedStream.Write(Encoding.ASCII.GetBytes headers)
                        use oversizedReader = new StreamReader(oversizedStream)

                        let oversizedStatus =
                            oversizedReader.ReadLineAsync(deadline.Token).GetAwaiter().GetResult()
                            |> Option.ofObj
                            |> Option.defaultValue ""

                        Expect.stringContains oversizedStatus "413" "oversized input rejected before reading body"

                        let malformed, _ = post alice "{broken"
                        Expect.equal malformed HttpStatusCode.BadRequest "malformed input stays at protocol boundary"
                        let _, stillRunning = post alice """{"kind":"sessions","id":"alive"}"""
                        Expect.equal (kind stillRunning) "sessions" "bad requests do not stop the service"
                        stop.Cancel()
                        server.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ok

                        let owners =
                            use store = Store.openDirectory (Path.Combine(directory, "store")) |> ok

                            store.Sessions()
                            |> ok
                            |> List.map (fun session -> session.principal, session.channel)
                            |> Set.ofList

                        Expect.equal
                            owners
                            (set [ "alice", "http"; "bob", "http" ])
                            "durable records preserve remote origin"

                        use restartStop = new CancellationTokenSource()
                        let restarted = AgentHost.serve directory restartStop.Token

                        try
                            let _, recovered = post alice (message "alice-only")

                            Expect.equal
                                (recovered.GetProperty("input").GetString())
                                (receiptA.GetProperty("input").GetString())
                                "HTTP receipt survives process restart"
                        finally
                            restartStop.Cancel()
                            restarted.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ok
                    finally
                        stop.Cancel()

                        try
                            server.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ignore
                        with _ ->
                            ()

                        Environment.SetEnvironmentVariable(aliceEnv, null)
                        Environment.SetEnvironmentVariable(bobEnv, null)
                        Directory.Delete(root, true) ] ]
