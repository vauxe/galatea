namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto

/// Loopback Responses HTTP SSE endpoint for tests running the real executable.
type internal MockProviderServer(?shellCommand: string) =
    let listener = new HttpListener()
    let stop = new CancellationTokenSource()

    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let handlers = ResizeArray<Task>()
    let mutable requestCount = 0
    let mutable shellSent = 0

    let endpoint =
        use reservation = new TcpListener(IPAddress.Loopback, 0)
        reservation.Start()
        let port = (reservation.LocalEndpoint :?> IPEndPoint).Port
        $"http://127.0.0.1:%d{port}/"

    do
        listener.Prefixes.Add endpoint
        listener.Start()

    let handle (context: HttpListenerContext) =
        task {
            use response = context.Response
            Expect.equal context.Request.HttpMethod "POST" "provider request method"
            Expect.equal context.Request.RawUrl "/responses" "provider request path"
            Expect.equal context.Request.Headers["Authorization"] "Bearer local-fixture" "fixture credentials"

            use reader = new StreamReader(context.Request.InputStream)
            let! body = reader.ReadToEndAsync(stop.Token)
            Interlocked.Increment(&requestCount) |> ignore
            use request = JsonDocument.Parse body
            let input = request.RootElement.GetProperty "input"

            let lastUser =
                input.EnumerateArray()
                |> Seq.choose (fun item ->
                    match item.TryGetProperty "role", item.TryGetProperty "content" with
                    | (true, role), (true, content) when
                        role.GetString() = "user" && content.ValueKind = JsonValueKind.String
                        ->
                        content.GetString() |> Option.ofObj
                    | _ -> None)
                |> Seq.tryLast
                |> Option.defaultValue "done"

            if lastUser.Contains("hold-response", StringComparison.Ordinal) then
                entered.TrySetResult() |> ignore
                do! release.Task.WaitAsync(TimeSpan.FromSeconds 15., stop.Token)

            let output, deltas =
                match shellCommand with
                | Some command when Interlocked.CompareExchange(&shellSent, 1, 0) = 0 ->
                    [| JsonSerializer.SerializeToElement
                           {| ``type`` = "function_call"
                              call_id = "shell-start"
                              name = "shell"
                              arguments = JsonSerializer.Serialize {| command = command |} |} |],
                    []
                | _ ->
                    let reply = "Mock reply: " + lastUser

                    [| JsonSerializer.SerializeToElement
                           {| ``type`` = "message"
                              role = "assistant"
                              content =
                               [| {| ``type`` = "output_text"
                                     text = reply |} |] |} |],
                    [ JsonSerializer.Serialize
                          {| ``type`` = "response.output_text.delta"
                             delta = reply |} ]

            let completed =
                JsonSerializer.Serialize
                    {| ``type`` = "response.completed"
                       response =
                        {| status = "completed"
                           output = output
                           usage =
                            {| input_tokens = 10
                               output_tokens = 10 |} |} |}

            let bytes =
                deltas @ [ completed ]
                |> List.map (fun event -> "data: " + event + "\n\n")
                |> String.concat ""
                |> Encoding.UTF8.GetBytes

            try
                response.ContentType <- "text/event-stream"
                response.ContentLength64 <- int64 bytes.Length
                do! response.OutputStream.WriteAsync(bytes.AsMemory(), stop.Token)
            with
            | :? IOException
            | :? ObjectDisposedException
            | :? HttpListenerException -> ()
        }

    let serving =
        task {
            try
                while not stop.IsCancellationRequested do
                    let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                    handlers.Add(handle context)
            with :? OperationCanceledException when stop.IsCancellationRequested ->
                ()
        }

    member _.Endpoint = endpoint
    member _.RequestCount = Volatile.Read(&requestCount)
    member _.Entered = entered.Task
    member _.Release() = release.TrySetResult() |> ignore

    member _.Providers =
        Map.ofList
            [ "mock",
              {| kind = "openai"
                 key_env = "GALATEA_FIXTURE_KEY"
                 base_url = endpoint |} ]

    member _.ModelConfig =
        {| provider = "mock"
           model = "mock-model"
           max_tokens = 1024 |}

    member this.Configure directory =
        Directory.CreateDirectory directory |> ignore

        File.WriteAllText(
            Path.Combine(directory, "config.json"),
            JsonSerializer.Serialize
                {| providers = this.Providers
                   model = this.ModelConfig |}
        )

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    use _stop = stop
                    use _listener = listener
                    release.TrySetResult() |> ignore
                    stop.Cancel()
                    do! serving

                    try
                        do! Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds 5.)
                    with :? OperationCanceledException when stop.IsCancellationRequested ->
                        ()
                }
            )
