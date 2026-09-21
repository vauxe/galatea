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

let tests =
    testList
        "codex transport"
        [ testList
              "unit"
              [ testCase "credential binding stays pinned when the selected file changes"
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
                            source.authorize CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        Expect.isTrue
                            (authorization.headers |> List.exists (fun (key, _) -> key = "Authorization"))
                            "selected credential authorizes the request"

                        File.WriteAllText(path, (auth "another").Replace("fixture-access", "other-access"))

                        let next =
                            source.authorize CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        Expect.equal
                            next.headers
                            authorization.headers
                            "changed files do not silently replace the process-bound principal"
                    finally
                        if File.Exists path then
                            File.Delete path ]
          testList
              "integration"
              [ testCase "Codex sends one response.create and reads bounded native frames"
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

                            Expect.isFalse
                                (body.RootElement.TryGetProperty("stream") |> fst)
                                "WebSocket has no HTTP stream field"

                            let bytes =
                                Encoding.UTF8.GetBytes
                                    "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}"

                            do! socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, deadline.Token)
                        }

                    let configuration =
                        Config.parse "{\"model\":{\"kind\":\"openai-chatgpt\",\"model\":\"fixture\"}}"
                        |> ok
                        |> _.model

                    let authorize: ProviderHttp.RequestAuthorizer =
                        fun _ ->
                            Task.FromResult
                                { headers = [ "Authorization", "Bearer fixture" ]
                                  onUnauthorized = None }

                    let frames = ResizeArray<string>()

                    CodexTransport.read
                        { configuration with
                            baseUrl = endpoint }
                        authorize
                        "{\"stream\":true,\"model\":\"fixture\",\"input\":[]}"
                        (fun value ->
                            frames.Add value
                            false)
                        deadline.Token
                    |> fun task -> task.GetAwaiter().GetResult()

                    server.GetAwaiter().GetResult()
                    Expect.equal frames.Count 1 "terminal native frame is delivered once" ] ]
