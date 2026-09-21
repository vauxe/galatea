module Galatea.App.AgentHostTests

open System
open System.Collections.Concurrent
open System.Globalization
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private invokeWith directory workingDirectory arguments (input: string) =
    let options = Cli.parse arguments |> requireOk "CLI"
    use source = new MemoryStream(Encoding.UTF8.GetBytes input)
    use output = new StringWriter(CultureInfo.InvariantCulture)
    use errors = new StringWriter(CultureInfo.InvariantCulture)

    let result =
        AgentHost.run
            { AgentHost.services () with
                dataDirectory = fun () -> directory }
            workingDirectory
            options
            source
            output
            errors
            CancellationToken.None
        |> fun pending -> pending.GetAwaiter().GetResult()

    result, output.ToString()

let private invoke directory mode input =
    invokeWith directory directory [| mode |] input

let private run directory mode input =
    let result, output = invoke directory mode input
    result |> requireOk "run" |> ignore
    output

let private outputText (output: string) =
    let line =
        output.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.exactlyOne

    use document = JsonDocument.Parse line
    document.RootElement.GetProperty("text").GetString()

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

let private chatReply identity text =
    let delta =
        if String.IsNullOrEmpty text then
            "{}"
        else
            "{\"content\":" + JsonSerializer.Serialize text + "}"

    sprintf
        "data: {\"id\":%s,\"choices\":[{\"index\":0,\"delta\":%s,\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
        (JsonSerializer.Serialize identity)
        delta

let ``agent host initialization and reopen use the six-fact store`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-agent-host-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        File.WriteAllText(Path.Combine(directory, "config.json"), "{\"model\":{\"kind\":\"stub\"}}")
        File.WriteAllText(Path.Combine(directory, "seed.md"), "Be exact.")

        Expect.equal (run directory "open" "first\n" |> outputText) "first" "first launch runs one model and reply path"
        File.Delete(Path.Combine(directory, "seed.md"))
        Expect.equal (run directory "open" "second\n" |> outputText) "second" "open resumes the same typed store"

        use connection =
            new SqliteConnection("Data Source=" + Path.Combine(directory, "store", "agent.sqlite"))

        connection.Open()
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;"

        use reader = command.ExecuteReader()
        let tables = ResizeArray<string>()

        while reader.Read() do
            tables.Add(reader.GetString 0)

        Expect.sequenceEqual
            tables
            [ "attempts"; "content_objects"; "events"; "operations"; "state"; "threads" ]
            "the runnable app stores the six durable facts"
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let ``serve keeps the scheduler alive after its console disconnects`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-serve-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        File.WriteAllText(Path.Combine(directory, "config.json"), "{\"model\":{\"kind\":\"stub\"}}")
        File.WriteAllText(Path.Combine(directory, "seed.md"), "Be exact.")
        run directory "open" "" |> ignore

        let options = Cli.parse [| "serve" |] |> requireOk "serve CLI"
        use source = new MemoryStream()
        use output = new StringWriter(CultureInfo.InvariantCulture)
        use errors = new StringWriter(CultureInfo.InvariantCulture)
        use cancellation = new CancellationTokenSource()

        let running =
            AgentHost.run
                { AgentHost.services () with
                    dataDirectory = fun () -> directory }
                directory
                options
                source
                output
                errors
                cancellation.Token

        Task.Delay(100).GetAwaiter().GetResult()
        Expect.isFalse running.IsCompleted "console EOF is a client disconnect, not host shutdown"
        cancellation.Cancel()

        running.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()
        |> requireOk "serve shutdown"
        |> ignore
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let ``cadence limit yields with durable work ready`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-cadence-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        File.WriteAllText(
            Path.Combine(directory, "config.json"),
            "{\"model\":{\"kind\":\"stub\"},\"limits\":{\"max_cadence_steps\":1}}"
        )

        File.WriteAllText(Path.Combine(directory, "seed.md"), "Be exact.")

        Expect.equal
            (run directory "open" "one\n" |> outputText)
            "one"
            "each wake continues the durable queue without treating the cadence boundary as failure"
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let ``startup recovery precedes adapter activation`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-recovery-order-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore
    let limits = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"
    let storeDirectory = Path.Combine(directory, "store")
    let recoveryEventId = EventId.derive [ "recovery-event" ] |> requireOk "event id"

    let recoveryOperationId =
        OperationId.derive [ EventId.toText recoveryEventId; "model" ]
        |> requireOk "model operation"
        |> OperationId.toText

    let missingCredential =
        "GALATEA_TEST_MISSING_" + Guid.NewGuid().ToString("N").ToUpperInvariant()

    try
        File.WriteAllText(
            Path.Combine(directory, "config.json"),
            sprintf "{\"model\":{\"kind\":\"openai-chat\",\"model\":\"test\",\"key_env\":\"%s\"}}" missingCredential
        )

        do
            let seed =
                ExactText.tryCreate limits.content.maxInlineUtf8Bytes "seed" |> requireOk "seed"

            let workingDirectory =
                ExactText.tryCreate 16_384L directory
                |> requireOk "working directory"
                |> NonBlankText.tryCreate
                |> requireOk "working directory"

            use store =
                AgentSession.create storeDirectory seed workingDirectory (Instant 1L) limits.content
                |> requireOk "create agent"

            let state = AgentSession.read limits.currentViews store |> requireOk "state"
            let source = EventSource.tryCreate "test" "recovery" None |> requireOk "source"

            AgentInbox.admit
                limits.content
                limits.work
                store
                recoveryEventId
                (AgentState.defaultThread state)
                source
                EventKind.Input
                [ ContentPart.Text seed ]
                2L
            |> requireOk "event"
            |> ignore

            AgentStore.startAttempt
                store
                recoveryOperationId
                AttemptKind.Execute
                "old-model"
                3L
                30_000L
                (Some [| 1uy |])
            |> requireOk "attempt"
            |> ignore

        let result, _ = invoke directory "open" ""
        Expect.isError result "provider activation still reports the missing credential"

        use reopened = AgentStore.openExisting storeDirectory |> requireOk "reopen store"

        let attempt =
            AgentStore.attemptsByOperation reopened recoveryOperationId
            |> requireOk "attempts"
            |> List.exactlyOne

        Expect.isSome attempt.completedAt "recovery terminates the interrupted attempt before provider activation"
        Expect.isSome attempt.outcome "recovery records the terminal outcome"
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let ``startup does not consume external event capacity`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-startup-capacity-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        File.WriteAllText(
            Path.Combine(directory, "config.json"),
            "{\"model\":{\"kind\":\"stub\"},\"limits\":{\"max_pending_events\":1}}"
        )

        File.WriteAllText(Path.Combine(directory, "seed.md"), "Be exact.")
        run directory "open" "" |> ignore
        let limits = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

        do
            use store =
                AgentStore.openExisting (Path.Combine(directory, "store"))
                |> requireOk "open store"

            let state = AgentSession.read limits.currentViews store |> requireOk "state"

            let text =
                ExactText.tryCreate limits.content.maxInlineUtf8Bytes "queued"
                |> requireOk "queued input"

            let source = EventSource.tryCreate "test" "queued" None |> requireOk "input source"
            let id = EventId.derive [ "queued-before-open" ] |> requireOk "input id"
            let work = AgentWorkLimits.tryCreate 1 128 64 |> requireOk "work limits"

            AgentInbox.admit
                limits.content
                work
                store
                id
                (AgentState.defaultThread state)
                source
                EventKind.Input
                [ ContentPart.Text text ]
                2L
            |> requireOk "queued event"
            |> ignore

        let result, output = invoke directory "open" ""
        result |> requireOk "open with a full input queue" |> ignore
        Expect.equal (outputText output) "queued" "opening drains accepted input at the configured capacity"
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let ``configured HTTP provider runs through the production loop`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-provider-e2e-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string * string option>()

    let server =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    for identity, reply in [ "startup", ""; "input", "configured reply" ] do
                        let! context = listener.GetContextAsync()
                        use reader = new StreamReader(context.Request.InputStream)

                        requests.Enqueue(reader.ReadToEnd(), context.Request.Headers["Authorization"] |> Option.ofObj)

                        context.Response.StatusCode <- 200
                        context.Response.ContentType <- "text/event-stream"
                        let bytes = Encoding.UTF8.GetBytes(chatReply identity reply)
                        do! context.Response.OutputStream.WriteAsync(bytes.AsMemory())
                        context.Response.OutputStream.Close()
                })
        )

    let keyEnvironment =
        "GALATEA_PROVIDER_E2E_" + Guid.NewGuid().ToString("N").ToUpperInvariant()

    let previous = Environment.GetEnvironmentVariable keyEnvironment

    try
        Environment.SetEnvironmentVariable(keyEnvironment, "test-key")

        let config =
            JsonSerializer.Serialize
                {| model =
                    {| kind = "openai-chat"
                       model = "test-model"
                       base_url = prefix.TrimEnd '/'
                       key_env = keyEnvironment |} |}

        File.WriteAllText(Path.Combine(directory, "config.json"), config)
        File.WriteAllText(Path.Combine(directory, "seed.md"), "Be exact.")

        Expect.equal
            (run directory "open" "provider input\n" |> outputText)
            "configured reply"
            "the configured provider completes through the same durable loop"

        if not (server.Wait(TimeSpan.FromSeconds 5.0)) then
            failtest "the configured provider did not receive both model calls"

        server.GetAwaiter().GetResult()
        let captured = requests |> Seq.toArray
        Expect.equal captured.Length 2 "startup and input each reach the configured endpoint"

        for _, authorization in captured do
            Expect.equal authorization (Some "Bearer test-key") "only the configured credential is sent"
    finally
        Environment.SetEnvironmentVariable(keyEnvironment, previous)
        listener.Stop()

        if Directory.Exists directory then
            Directory.Delete(directory, true)

let ``bare launch initializes once and preserves existing thread bindings`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-startup-" + Guid.NewGuid().ToString("N"))

    let data = Path.Combine(root, "data")
    let firstWorkspace = Path.Combine(root, "first")
    let secondWorkspace = Path.Combine(root, "second")
    Directory.CreateDirectory firstWorkspace |> ignore
    Directory.CreateDirectory secondWorkspace |> ignore

    try
        let first, output = invokeWith data firstWorkspace [||] "hello\n"
        let first = first |> requireOk "first launch"
        Expect.equal (outputText output) "hello" "bundled stub runs without setup"

        if not (OperatingSystem.IsWindows()) then
            Expect.equal
                (File.GetUnixFileMode data)
                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                "new application data is private to its OS account"

        let configuration = File.ReadAllText(Path.Combine(data, "config.json"))
        Expect.isTrue (File.Exists(Path.Combine(data, "seed.md"))) "bundled seed installed"
        let second, _ = invokeWith data secondWorkspace [||] ""
        let second = second |> requireOk "second launch"
        Expect.equal first.agent second.agent "same durable agent"
        Expect.notEqual first.thread second.thread "new conversation on normal launch"
        Expect.equal (File.ReadAllText(Path.Combine(data, "config.json"))) configuration "configuration preserved"

        let resumed, _ =
            invokeWith data secondWorkspace [| "--thread"; ThreadId.toText first.thread |] ""

        Expect.equal (resumed |> requireOk "resume").thread first.thread "explicit conversation restored"

        let limits = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

        do
            use store =
                AgentSession.openExisting limits.currentViews (Path.Combine(data, "store"))
                |> requireOk "store"

            for id, expected in [ first.thread, firstWorkspace; second.thread, secondWorkspace ] do
                let thread = AgentSession.readThread id store |> requireOk "thread" |> Option.get

                Expect.equal
                    (ThreadContext.workingDirectory thread |> NonBlankText.text |> ExactText.value)
                    expected
                    "workspace remains bound"

        File.WriteAllText(Path.Combine(data, "config.json"), "invalid")
        let invalid, _ = invokeWith data firstWorkspace [||] ""
        Expect.isError invalid "invalid config is not reset"
        Expect.equal (File.ReadAllText(Path.Combine(data, "config.json"))) "invalid" "invalid file preserved"
        File.Delete(Path.Combine(data, "config.json"))
        let missing, _ = invokeWith data firstWorkspace [||] ""
        Expect.isError missing "existing store without config fails"
        Expect.isFalse (File.Exists(Path.Combine(data, "config.json"))) "existing authority is not silently replaced"
    finally
        Directory.Delete(root, true)

let ``startup refuses an occupied or invalid store`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-startup-refusal-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        let first, _ = invokeWith directory directory [||] ""
        first |> requireOk "initialize" |> ignore
        let limits = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"
        let database = Path.Combine(directory, "store", "agent.sqlite")

        do
            use store =
                AgentSession.openExisting limits.currentViews (Path.Combine(directory, "store"))
                |> requireOk "store"

            let busy, _ = invokeWith directory directory [||] ""
            Expect.isError busy "a second host cannot acquire the store"

        File.WriteAllText(database, "invalid database")
        let invalid, _ = invokeWith directory directory [||] ""
        Expect.isError invalid "invalid store is not initialized again"
        Expect.equal (File.ReadAllText database) "invalid database" "invalid store preserved"
    finally
        Directory.Delete(directory, true)

let tests =
    testList
        "Galatea.App.AgentHostTests"
        [ testList
              "e2e"
              [ testCase
                    "bare launch initializes once and preserves existing thread bindings"
                    ``bare launch initializes once and preserves existing thread bindings``
                testCase "startup refuses an occupied or invalid store" ``startup refuses an occupied or invalid store``
                testCase
                    "agent host initialization and reopen use the six-fact store"
                    ``agent host initialization and reopen use the six-fact store``
                testCase
                    "serve keeps the scheduler alive after its console disconnects"
                    ``serve keeps the scheduler alive after its console disconnects``
                testCase "cadence limit yields with durable work ready" ``cadence limit yields with durable work ready``
                testCase "startup recovery precedes adapter activation" ``startup recovery precedes adapter activation``
                testCase
                    "startup does not consume external event capacity"
                    ``startup does not consume external event capacity``
                testCase
                    "configured HTTP provider runs through the production loop"
                    ``configured HTTP provider runs through the production loop`` ] ]
