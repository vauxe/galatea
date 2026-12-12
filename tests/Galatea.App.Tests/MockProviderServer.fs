namespace Galatea.App

open System
open System.IO
open System.Net
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Expecto

/// Loopback Responses HTTP SSE endpoint for tests running the real executable.
type internal MockProviderServer
    (
        ?shellCommand: string,
        ?toolCall: ToolCall,
        ?toolCallAt: int,
        ?script: Map<int, ToolCall>,
        ?emitDeltas: bool,
        ?observeRequest: JsonElement -> unit,
        ?reply: int -> string
    ) =
    let listener, endpoint = Fixtures.listenHttp ()
    let stop = new CancellationTokenSource()

    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let handlers = ResizeArray<Task>()
    let mutable requestCount = 0
    let mutable imageCount = 0

    let firstCall =
        toolCall
        |> Option.orElseWith (fun () ->
            shellCommand
            |> Option.map (fun command ->
                {
                    id = "shell-start"
                    name = "shell"
                    arguments = TestJson.text (TestJson.objectValue [ "command", box (command) ])
                }))

    let respond (context: HttpListenerContext) =
        task {
            let response = context.Response

            Expect.equal context.Request.HttpMethod "POST" "provider request method"
            Expect.equal context.Request.RawUrl "/responses" "provider request path"
            Expect.equal context.Request.Headers["Authorization"] "Bearer local-fixture" "fixture credentials"

            use reader = new StreamReader(context.Request.InputStream)
            let! body = reader.ReadToEndAsync(stop.Token)
            let requestNumber = Interlocked.Increment(&requestCount)
            use request = JsonDocument.Parse body
            observeRequest |> Option.iter (fun observe -> observe request.RootElement)
            let input = request.RootElement.GetProperty "input"

            for item in input.EnumerateArray() do
                match item.TryGetProperty "content" with
                | true, content when content.ValueKind = JsonValueKind.Array ->
                    for part in content.EnumerateArray() do
                        match part.TryGetProperty "type" with
                        | true, kind when kind.GetString() = "input_image" ->
                            Expect.stringStarts
                                (part.GetProperty("image_url").GetString() |> nonNull)
                                "data:image/"
                                "native image payload"

                            Interlocked.Increment(&imageCount) |> ignore
                        | _ -> ()
                | _ -> ()

            let lastUser =
                input.EnumerateArray()
                |> Seq.choose (fun item ->
                    match item.TryGetProperty "role", item.TryGetProperty "content" with
                    | (true, role), (true, content) when role.GetString() = "user" ->
                        if content.ValueKind = JsonValueKind.String then
                            content.GetString() |> Option.ofObj
                        else
                            Some "done"
                    | _ -> None)
                |> Seq.tryLast
                |> Option.defaultValue "done"

            if lastUser.Contains("hold-response", StringComparison.Ordinal) then
                entered.TrySetResult() |> ignore
                do! release.Task.WaitAsync(TimeSpan.FromSeconds 15., stop.Token)

            let output, deltas =
                let planned =
                    match script with
                    | Some calls -> Map.tryFind requestNumber calls
                    | None when requestNumber = defaultArg toolCallAt 1 -> firstCall
                    | None -> None

                match planned with
                | Some call ->
                    [|
                        TestJson.element (
                            TestJson.objectValue
                                [
                                    "type", box ("function_call")
                                    "call_id", box (call.id)
                                    "name", box (call.name)
                                    "arguments", box (call.arguments)
                                ]
                        )
                    |],
                    []
                | _ ->
                    let reply =
                        match reply with
                        | Some respond -> respond requestNumber
                        | None -> "Mock reply: " + lastUser

                    [|
                        TestJson.element (
                            TestJson.objectValue
                                [
                                    "type", box ("message")
                                    "role", box ("assistant")
                                    "content",
                                    box (
                                        [|
                                            (TestJson.objectValue [ "type", box ("output_text"); "text", box (reply) ])
                                        |]
                                    )
                                ]
                        )
                    |],
                    [
                        if defaultArg emitDeltas true then
                            TestJson.text (
                                TestJson.objectValue
                                    [ "type", box ("response.output_text.delta"); "delta", box (reply) ]
                            )
                    ]

            let completed =
                TestJson.text (
                    TestJson.objectValue
                        [
                            "type", box ("response.completed")
                            "response",
                            box (
                                (TestJson.objectValue
                                    [
                                        "status", box ("completed")
                                        "output", box (output)
                                        "usage",
                                        box (
                                            (TestJson.objectValue
                                                [ "input_tokens", box (10); "output_tokens", box (10) ])
                                        )
                                    ])
                            )
                        ]
                )

            let bytes =
                deltas @ [ completed ]
                |> List.map (fun event -> "data: " + event + "\n\n")
                |> String.concat ""
                |> Encoding.UTF8.GetBytes

            response.ContentType <- "text/event-stream"
            response.ContentLength64 <- int64 bytes.Length
            do! response.OutputStream.WriteAsync(bytes.AsMemory(), stop.Token)
        }

    let handle (context: HttpListenerContext) =
        task {
            let response = context.Response

            try
                do! respond context
                response.Close()
            with failure ->
                response.Abort()
                return Runtime.ExceptionServices.ExceptionDispatchInfo.Throw failure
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
    member _.ImageCount = Volatile.Read(&imageCount)
    member _.Release() = release.TrySetResult() |> ignore

    member _.Providers =
        Map.ofList
            [
                "mock",
                (TestJson.objectValue
                    [
                        "kind", box ("openai")
                        "key_env", box ("GALATEA_FIXTURE_KEY")
                        "base_url", box (endpoint)
                    ])
            ]

    member _.ModelConfig =
        (JsonElement.Parse """{"provider":"mock","model":"mock-model","max_tokens":1024}""")

    member this.Configure directory =
        Directory.CreateDirectory directory |> ignore

        File.WriteAllText(
            Path.Combine(directory, "config.json"),
            TestJson.text (TestJson.objectValue [ "providers", box (this.Providers); "model", box (this.ModelConfig) ])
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
