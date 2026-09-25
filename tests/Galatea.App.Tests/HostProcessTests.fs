module Galatea.App.HostProcessTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

let private waitUntil label predicate =
    let timer = Stopwatch.StartNew()

    while not (predicate ()) do
        Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 15.) ("timeout: " + label)
        Thread.Sleep 20

let private parse (text: string) =
    use document = JsonDocument.Parse text
    document.RootElement.Clone()

let private text name (value: JsonElement) =
    value.GetProperty(name: string).GetString()

let private hasId id (value: JsonElement) =
    match value.TryGetProperty "id" with
    | true, value -> value.GetString() = id
    | _ -> false

let private alive pid =
    let path = $"/proc/%d{pid}/stat"

    try
        let stat = File.ReadAllText path
        stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')[0] <> "Z"
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> false

let private start data work arguments =
    let info =
        ProcessStartInfo("dotnet", WorkingDirectory = work, UseShellExecute = false)

    info.ArgumentList.Add(typeof<HostConfiguration>.Assembly.Location)
    arguments |> List.iter info.ArgumentList.Add
    info.Environment["XDG_DATA_HOME"] <- data
    info.Environment["GALATEA_FIXTURE_KEY"] <- "local-fixture"
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    Process.Start info |> Option.ofObj |> Option.get

type private Client(data, work) =
    let child = start data work [ "open" ]
    let errors = child.StandardError.ReadToEndAsync()
    let events = Channel.CreateUnbounded<JsonElement>()
    let mutable closed = false

    let pump =
        task {
            try
                let mutable reading = true

                while reading do
                    let! line = child.StandardOutput.ReadLineAsync()

                    match Option.ofObj line with
                    | None -> reading <- false
                    | Some line -> events.Writer.TryWrite(parse line) |> ignore

                events.Writer.TryComplete() |> ignore
            with error ->
                events.Writer.TryComplete error |> ignore
                return raise error
        }

    member _.Pid = child.Id

    member _.SendRaw line =
        child.StandardInput.WriteLine(line: string)
        child.StandardInput.Flush()

    member this.Send(value: obj) =
        this.SendRaw(JsonSerializer.Serialize value)

    member _.Until predicate =
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
        let mutable found = None

        while found.IsNone do
            let event = events.Reader.ReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult()

            if predicate event then
                found <- Some event

        found.Value

    member this.Message id selector message =
        this.Send
            {| kind = "message"
               id = id
               session = selector
               text = message |}

        let receipt = this.Until(hasId id)
        Expect.equal (text "kind" receipt) "accepted" (receipt.GetRawText())
        receipt

    member this.Sessions id =
        this.Send {| kind = "sessions"; id = id |}

        (this.Until(hasId id)).GetProperty("items").GetProperty("entries").EnumerateArray()
        |> Seq.toList

    member _.Close() =
        if not closed then
            closed <- true
            child.StandardInput.Close()
            Expect.isTrue (child.WaitForExit 10000) "open exits after receipts"
            Expect.equal child.ExitCode 0 (errors.GetAwaiter().GetResult())
            pump.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

    member _.Remaining() =
        let remaining = ResizeArray<JsonElement>()
        let mutable event = Unchecked.defaultof<JsonElement>

        while events.Reader.TryRead(&event) do
            remaining.Add event

        Seq.toList remaining

    interface IDisposable with
        member _.Dispose() =
            if not child.HasExited then
                child.Kill(true)
                child.WaitForExit()

            child.Dispose()

let private hostChildren (client: Client) =
    let path = $"/proc/%d{client.Pid}/task/%d{client.Pid}/children"

    if File.Exists path then
        File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun pid ->
            let command = $"/proc/%s{pid}/cmdline"

            if
                File.Exists command
                && File.ReadAllText(command).Contains("--detach", StringComparison.Ordinal)
            then
                Some(Int32.Parse pid)
            else
                None)
    else
        [||]

type private Provider() =
    let listener = new HttpListener()
    let stop = new CancellationTokenSource()

    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let requests = ConcurrentQueue<string>()
    let handlers = ResizeArray<Task>()
    let mutable timerSent = 0

    let port =
        use reservation = new TcpListener(IPAddress.Loopback, 0)
        reservation.Start()
        (reservation.LocalEndpoint :?> IPEndPoint).Port

    do
        listener.Prefixes.Add $"http://127.0.0.1:%d{port}/"
        listener.Start()

    let handle (context: HttpListenerContext) =
        task {
            use reader = new StreamReader(context.Request.InputStream)
            let! body = reader.ReadToEndAsync(stop.Token)
            requests.Enqueue body
            let request = parse body
            let input = request.GetProperty("input").GetRawText()

            if input.Contains("hold-response", StringComparison.Ordinal) then
                entered.TrySetResult() |> ignore
                do! release.Task.WaitAsync(TimeSpan.FromSeconds 15., stop.Token)

            let output: JsonElement array =
                if
                    input.Contains("schedule-reminder", StringComparison.Ordinal)
                    && Interlocked.CompareExchange(&timerSent, 1, 0) = 0
                then
                    let arguments =
                        JsonSerializer.Serialize
                            {| operation = "schedule"
                               due = DateTime.UtcNow.AddSeconds(3.).ToString("O")
                               text = "reminder-fired" |}

                    [| JsonSerializer.SerializeToElement
                           {| ``type`` = "function_call"
                              call_id = "reminder"
                              name = "timer"
                              arguments = arguments |} |]
                else
                    [| JsonSerializer.SerializeToElement
                           {| ``type`` = "message"
                              role = "assistant"
                              content =
                               [| {| ``type`` = "output_text"
                                     text = "done" |} |] |} |]

            let bytes =
                JsonSerializer.SerializeToUtf8Bytes
                    {| status = "completed"
                       output = output
                       usage =
                        {| input_tokens = 10
                           output_tokens = 10 |} |}

            context.Response.ContentType <- "application/json"
            context.Response.ContentLength64 <- int64 bytes.Length
            do! context.Response.OutputStream.WriteAsync(bytes.AsMemory(), stop.Token)
            context.Response.Close()
        }

    let serving =
        task {
            try
                while not stop.IsCancellationRequested do
                    let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                    handlers.Add(handle context)
            with :? OperationCanceledException ->
                ()
        }

    member _.Port = port
    member _.RequestCount = requests.Count
    member _.Entered = entered.Task
    member _.Release() = release.TrySetResult() |> ignore
    member _.TimerSent = Volatile.Read(&timerSent) = 1

    member _.SawTimer =
        requests
        |> Seq.exists (fun request -> request.Contains("reminder-fired", StringComparison.Ordinal))

    interface IDisposable with
        member _.Dispose() =
            release.TrySetResult() |> ignore
            stop.Cancel()
            serving.GetAwaiter().GetResult()
            listener.Close()
            Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
            stop.Dispose()

let private count database sql =
    use connection =
        new SqliteConnection(
            SqliteConnectionStringBuilder(DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false)
                .ToString()
        )

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- sql
    unbox<int64> (command.ExecuteScalar())

let tests =
    testList
        "shared host processes"
        [ testList
              "integration"
              [ testCase "clients share work, survive disconnect, and release idle ownership"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process and Unix socket regression"

                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-host-" + Guid.NewGuid().ToString("N"))

                    let dataRoot = Path.Combine(root, "data")
                    let data = Path.Combine(dataRoot, "galatea")
                    let firstWork, secondWork = Path.Combine(root, "a"), Path.Combine(root, "b")

                    for path in [ data; firstWork; secondWork ] do
                        Directory.CreateDirectory path |> ignore

                    use provider = new Provider()
                    let clients = ResizeArray<Client>()
                    let hosts = HashSet<int>()

                    let client work =
                        let value = new Client(dataRoot, work)
                        clients.Add value
                        value

                    let remember value =
                        hostChildren value |> Array.iter (hosts.Add >> ignore)

                    let path = Path.Combine(data, "clients.socket")
                    let database = Path.Combine(data, "store", "agent.sqlite")

                    let modelCalls () =
                        count database "SELECT COUNT(*) FROM calls WHERE kind = 'model';"

                    let idle () =
                        waitUntil "idle host exits" (fun () -> not (File.Exists path))

                    let binding selector sessions =
                        sessions
                        |> List.find (fun item -> text "selector" item = selector)
                        |> fun item -> item.GetProperty("binding")

                    try
                        File.WriteAllText(
                            Path.Combine(data, "config.json"),
                            JsonSerializer.Serialize
                                {| model =
                                    {| kind = "openai-responses"
                                       model = "fixture"
                                       key_env = "GALATEA_FIXTURE_KEY"
                                       max_tokens = 1024
                                       base_url = $"http://127.0.0.1:%d{provider.Port}/v1" |} |}
                        )

                        let first, second = client firstWork, client secondWork
                        first.Message "a" "a" "hold-response" |> ignore
                        second.Message "b" "b" "ordinary" |> ignore
                        provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()
                        remember first
                        remember second
                        Expect.equal hosts.Count 1 "two clients share one detached host"
                        let host = Seq.exactlyOne hosts

                        let named =
                            second.Sessions "rename-target"
                            |> List.find (fun session -> text "selector" session = "a")

                        Expect.equal
                            (text "preview" named)
                            "hold-response"
                            "user input names the session before the model reply"

                        Expect.equal
                            (named.GetProperty("title").ValueKind)
                            JsonValueKind.Null
                            "no model-generated title"

                        second.Send
                            {| kind = "rename"
                               id = "rename-title"
                               session_id = text "session" named
                               title = "手动命名" |}

                        let renamed = second.Until(hasId "rename-title")
                        Expect.equal (text "kind" renamed) "renamed" "rename returns a metadata receipt"

                        let broadcast =
                            first.Until(fun item ->
                                text "kind" item = "session"
                                && item.GetProperty("title").ValueKind = JsonValueKind.String
                                && text "title" item = "手动命名")

                        Expect.equal
                            (text "session" broadcast)
                            (text "session" named)
                            "other client sees the same renamed session"

                        first.Close()
                        Expect.isTrue (alive host) "origin exit does not kill host"
                        let sessions = second.Sessions "still-connected"
                        Expect.equal (binding "a" sessions |> text "workdir") firstWork "first client directory"
                        Expect.equal (binding "b" sessions |> text "workdir") secondWork "second client directory"

                        Expect.isFalse
                            ((binding "a" sessions).GetProperty("read_scope").EnumerateArray()
                             |> Seq.exists (fun scope -> scope.GetString() = secondWork))
                            "first Session cannot read the second workspace"

                        second.Close()
                        Thread.Sleep 1300
                        Expect.isTrue (alive host) "running model work prevents idle exit"
                        provider.Release()
                        waitUntil "work completes and host exits" (fun () -> not (alive host))
                        Expect.isFalse (File.Exists path) "shutdown removed its socket"

                        Expect.equal
                            (count database "SELECT COUNT(*) FROM calls WHERE state <> 'settled';")
                            0L
                            "all Calls settled"

                        Expect.equal (modelCalls ()) 2L "each original input ran once"
                        Expect.equal provider.RequestCount 2 "session naming and renaming make no provider requests"

                        let reopened = client secondWork
                        reopened.Message "a" "a" "hold-response" |> ignore

                        let savedTitle =
                            reopened.Sessions "saved-title"
                            |> List.find (fun session -> text "selector" session = "a")

                        Expect.equal
                            (text "title" savedTitle)
                            "手动命名"
                            "title persists through backend restart and duplicate delivery"

                        Expect.equal
                            (reopened.Sessions "reopened" |> binding "a" |> text "workdir")
                            firstWork
                            "saved directory survives reconnect"

                        remember reopened
                        reopened.Close()
                        idle ()
                        Expect.equal (modelCalls ()) 2L "redelivery does not rerun model"

                        for index, delay in [ 0, 850; 1, 1000; 2, 1100 ] do
                            let racing = client secondWork
                            racing.Message ($"race-%d{index}") "a" "ordinary-followup" |> ignore
                            remember racing
                            racing.Close()
                            Thread.Sleep delay

                        idle ()
                        Expect.equal (modelCalls ()) 5L "work admitted near idle shutdown survives"

                        Expect.equal
                            (count database "SELECT COUNT(*) FROM calls WHERE state <> 'settled';")
                            0L
                            "idle-boundary work settled"

                        let duplicate = client secondWork
                        duplicate.SendRaw "{broken-json"
                        duplicate.Until(fun event -> text "kind" event = "problem") |> ignore

                        let repeated =
                            {| kind = "message"
                               id = "twice"
                               session = "a"
                               text = "ordinary-followup" |}

                        duplicate.Send repeated
                        duplicate.Send repeated
                        remember duplicate
                        duplicate.Close()

                        let receipts =
                            duplicate.Remaining()
                            |> List.filter (fun event -> text "kind" event = "accepted" && hasId "twice" event)

                        Expect.equal receipts.Length 2 "EOF waits for every duplicate receipt"
                        idle ()
                        Expect.equal (modelCalls ()) 6L "duplicate identity creates one model Call"

                        let timer = client firstWork
                        timer.Message "timer" "timer" "schedule-reminder" |> ignore
                        remember timer
                        timer.Close()
                        waitUntil "timer requested" (fun () -> provider.TimerSent)
                        Thread.Sleep 1500
                        Expect.isTrue (File.Exists path) "future timer keeps the host alive"
                        idle ()

                        Expect.isGreaterThan
                            (count database "SELECT COUNT(*) FROM deferred_results;")
                            0L
                            "timer recorded"

                        Expect.equal
                            (count database "SELECT COUNT(*) FROM deferred_results WHERE state = 'pending';")
                            0L
                            "timer completed"

                        Expect.isTrue provider.SawTimer "timer delivered to model"

                        use foreground = start dataRoot firstWork [ "serve" ]
                        let errors = foreground.StandardError.ReadToEndAsync()
                        let output = foreground.StandardOutput.ReadToEndAsync()
                        hosts.Add foreground.Id |> ignore
                        waitUntil "explicit serve listens" (fun () -> File.Exists path)

                        try
                            use peer =
                                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                            peer.ReceiveTimeout <- 5000
                            peer.Connect(UnixDomainSocketEndPoint path)
                            use stream = new NetworkStream(peer, false)
                            stream.Write(Encoding.UTF8.GetBytes "{\"kind\":\"sessions\",\"id\":\"half-close\"}\n")
                            peer.Shutdown SocketShutdown.Send
                            use reader = new StreamReader(stream)

                            let packets =
                                reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                |> Array.map parse

                            Expect.isTrue
                                (packets |> Array.exists (hasId "half-close"))
                                "half-close receives durable reply"

                            Thread.Sleep 1300
                            Expect.isFalse foreground.HasExited "explicit serve persists while idle"
                            let extra = client secondWork
                            extra.Sessions "existing-host" |> ignore
                            Expect.isEmpty (hostChildren extra) "client attaches without spawning another host"
                            extra.Close()
                        finally
                            if not foreground.HasExited then
                                kill (foreground.Id, 15) |> ignore

                            Expect.isTrue (foreground.WaitForExit 10000) "foreground shutdown completed"
                            Expect.equal foreground.ExitCode 0 (errors.GetAwaiter().GetResult())
                            output.GetAwaiter().GetResult() |> ignore
                    finally
                        provider.Release()

                        for value in clients do
                            (value :> IDisposable).Dispose()

                        for host in hosts do
                            if alive host then
                                kill (host, 15) |> ignore
                                waitUntil "test host cleanup" (fun () -> not (alive host))

                        Directory.Delete(root, true) ] ]
