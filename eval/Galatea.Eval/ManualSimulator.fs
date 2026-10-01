module Galatea.Eval.ManualSimulator

// A local wire fixture for visual inspection. Its text is authored here, not by a model.

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

let private utf8 = UTF8Encoding(false)
let private json value = JsonSerializer.Serialize(value)

let private require condition message =
    if not condition then
        failwith message

let private field (value: JsonElement) name = value.GetProperty(name: string)

let private text (value: JsonElement) =
    value.GetString() |> Option.ofObj |> Option.defaultValue ""

let private stringField value name = field value name |> text

let private optional (value: JsonElement) name =
    match value.TryGetProperty(name: string) with
    | true, found -> Some found
    | _ -> None

let private outputText value =
    {| ``type`` = "output_text"
       text = value
       annotations = ([||]: obj array)
       logprobs = ([||]: obj array) |}

let private message identity status value =
    {| ``type`` = "message"
       id = identity
       role = "assistant"
       status = status
       content =
        if status = "in_progress" then
            [||]
        else
            [| outputText value |] |}

let private reasoning identity status value =
    {| ``type`` = "reasoning"
       id = identity
       status = status
       summary =
        if status = "in_progress" then
            [||]
        else
            [| {| ``type`` = "summary_text"
                  text = value |} |] |}

let private fixtureText =
    "Galatea local simulator fixture: the sample has three blue stars.\n"

type private Fixture(output: string) =
    let gate = obj ()
    let runId = Guid.NewGuid().ToString("N")
    let mutable step = 0
    let mutable error: string option = None

    member _.Step = lock gate (fun () -> step)
    member _.Error = lock gate (fun () -> error)

    member _.Fail message =
        lock gate (fun () -> error <- Some message)

    member _.Respond(request: JsonElement) =
        lock gate (fun () ->
            require (stringField request "model" = "gpt-6-luna") "Unexpected model identifier"
            require ((field request "stream").GetBoolean()) "Responses streaming was not requested"
            require (stringField (field request "reasoning") "effort" = "medium") "Unexpected reasoning effort"

            require
                (stringField (field request "reasoning") "summary" = "auto")
                "Reasoning summaries were not requested"

            let input = (field request "input").EnumerateArray() |> Seq.toArray
            require (input.Length > 0) "The conversation is empty"
            let latest = Array.last input

            let completing =
                optional latest "type"
                |> Option.exists (fun value -> text value = "function_call_output")

            if not completing then
                require
                    (optional latest "role" |> Option.exists (fun value -> text value = "user"))
                    "Expected a new input or the sample tool result"

                require
                    (field request "tools"
                     |> fun tools ->
                         tools.EnumerateArray()
                         |> Seq.exists (fun tool -> stringField tool "name" = "open"))
                    "The native open tool was not published"
            else
                let callId = stringField latest "call_id"

                require
                    (callId.StartsWith("sim-open-", StringComparison.Ordinal)
                     && (input
                         |> Seq.exists (fun item ->
                             optional item "type"
                             |> Option.exists (fun value -> text value = "function_call")
                             && stringField item "call_id" = callId)))
                    "The native function call was not replayed"

                require
                    ((field latest "output").GetRawText().Contains(fixtureText.Trim(), StringComparison.Ordinal))
                    "The tool result did not contain the opened fixture"

            let number = step + 1
            let requestPath = Path.Combine(output, sprintf "request-%03d.json" number)

            File.WriteAllText(
                requestPath,
                JsonSerializer.Serialize(request, JsonSerializerOptions(WriteIndented = true))
                + "\n",
                utf8
            )

            let responseId = sprintf "resp_sim_%s_%03d" runId number

            let summary =
                if not completing then
                    "I will read the local sample and use its contents in the answer."
                else
                    "The tool returned the sample text; I can now answer from that result."

            let preamble = "I’ll open the sample file and check its contents.\n"

            let final =
                "## Local sample\n\nThe file says there are **three blue stars**.\n\nSource: `sample.txt`."

            let events = ResizeArray<string>()
            let completedItems = ResizeArray<obj>()
            let createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()

            let emit (kind: string) (data: obj) =
                let body = (JsonSerializer.SerializeToNode(data) |> nonNull).AsObject()
                body["type"] <- Json.Nodes.JsonValue.Create kind
                body["sequence_number"] <- Json.Nodes.JsonValue.Create events.Count
                events.Add("event: " + kind + "\ndata: " + body.ToJsonString() + "\n\n")

            let itemEvent suffix index (item: obj) =
                emit ("response.output_item." + suffix) {| output_index = index; item = item |}

                if suffix = "done" then
                    completedItems.Add item

            // Usage is fixture data, not a tokenizer or measured provider bill.
            let response status =
                {| id = responseId
                   ``object`` = "response"
                   created_at = createdAt
                   status = status
                   access_programs = (null: obj | null)
                   metadata = (null: obj | null)
                   temperature = (null: obj | null)
                   top_p = (null: obj | null)
                   error = (null: obj | null)
                   incomplete_details = (null: obj | null)
                   instructions = (null: obj | null)
                   model = "gpt-6-luna"
                   output = completedItems.ToArray()
                   parallel_tool_calls = false
                   tools = field request "tools"
                   tool_choice = "auto"
                   reasoning =
                    {| effort = "medium"
                       summary = "auto" |}
                   usage =
                    if status <> "completed" then
                        null
                    else
                        box
                            {| input_tokens = 32
                               output_tokens = 24
                               total_tokens = 56
                               input_tokens_details = {| cached_tokens = 0 |}
                               output_tokens_details = {| reasoning_tokens = 12 |} |} |}

            emit "response.created" {| response = response "in_progress" |}
            emit "response.in_progress" {| response = response "in_progress" |}
            let reasoningId = sprintf "rs_sim_%s_%03d" runId number
            itemEvent "added" 0 (reasoning reasoningId "in_progress" "")

            let summaryPart suffix value =
                emit
                    ("response.reasoning_summary_part." + suffix)
                    {| item_id = reasoningId
                       output_index = 0
                       summary_index = 0
                       part =
                        {| ``type`` = "summary_text"
                           text = value |} |}

            summaryPart "added" ""

            for value in
                [ summary.Substring(0, summary.Length / 2)
                  summary.Substring(summary.Length / 2) ] do
                emit
                    "response.reasoning_summary_text.delta"
                    {| item_id = reasoningId
                       output_index = 0
                       summary_index = 0
                       delta = value |}

            emit
                "response.reasoning_summary_text.done"
                {| item_id = reasoningId
                   output_index = 0
                   summary_index = 0
                   text = summary |}

            summaryPart "done" summary
            itemEvent "done" 0 (reasoning reasoningId "completed" summary)

            let streamMessage identity (chunks: string list) =
                itemEvent "added" 1 (message identity "in_progress" "")

                let contentPart suffix value =
                    emit
                        ("response.content_part." + suffix)
                        {| item_id = identity
                           output_index = 1
                           content_index = 0
                           part = outputText value |}

                contentPart "added" ""

                for value in chunks do
                    emit
                        "response.output_text.delta"
                        {| item_id = identity
                           output_index = 1
                           content_index = 0
                           delta = value
                           logprobs = ([||]: obj array) |}

                let complete = String.concat "" chunks

                emit
                    "response.output_text.done"
                    {| item_id = identity
                       output_index = 1
                       content_index = 0
                       text = complete
                       logprobs = ([||]: obj array) |}

                contentPart "done" complete
                itemEvent "done" 1 (message identity "completed" complete)

            if not completing then
                streamMessage (sprintf "msg_sim_preamble_%s_%03d" runId number) [ preamble ]
                let arguments = "{\"path\":\"sample.txt\"}"
                let itemId = sprintf "fc_sim_%s_%03d" runId number
                let callId = sprintf "sim-open-%s_%03d" runId number

                let call status arguments =
                    {| ``type`` = "function_call"
                       id = itemId
                       call_id = callId
                       name = "open"
                       arguments = arguments
                       status = status |}

                itemEvent "added" 2 (call "in_progress" "")

                for chunk in [ "{\"path\":"; "\"sample.txt\"}" ] do
                    emit
                        "response.function_call_arguments.delta"
                        {| item_id = itemId
                           output_index = 2
                           delta = chunk |}

                emit
                    "response.function_call_arguments.done"
                    {| item_id = itemId
                       output_index = 2
                       arguments = arguments |}

                itemEvent "done" 2 (call "completed" arguments)
            else
                let split = final.IndexOf("The file", StringComparison.Ordinal)

                streamMessage
                    (sprintf "msg_sim_final_%s_%03d" runId number)
                    [ final.Substring(0, split); final.Substring split ]

            emit "response.completed" {| response = response "completed" |}

            let wire = String.Concat events
            File.WriteAllText(Path.Combine(output, sprintf "response-%03d.sse" number), wire, utf8)
            step <- number
            events.ToArray())

let private allocatePort () =
    use probe = new TcpListener(IPAddress.Loopback, 0)
    probe.Start()
    let port = (probe.LocalEndpoint :?> IPEndPoint).Port
    probe.Stop()
    port

let private startServer port (fixture: Fixture) =
    let server = new HttpListener()
    server.Prefixes.Add(sprintf "http://127.0.0.1:%d/" port)
    server.Start()

    let handle (context: HttpListenerContext) =
        try
            require (context.Request.HttpMethod = "POST") "Unexpected provider method"
            require ((nonNull context.Request.Url).AbsolutePath = "/v1/responses") "Unexpected provider path"

            require
                (context.Request.ContentLength64 > 0L
                 && context.Request.ContentLength64 <= 1_048_576L)
                "Provider request size is outside fixture bounds"

            use reader = new StreamReader(context.Request.InputStream, utf8)
            use request = JsonDocument.Parse(reader.ReadToEnd())
            let events = fixture.Respond(request.RootElement)
            context.Response.StatusCode <- 200
            context.Response.ContentType <- "text/event-stream"
            context.Response.SendChunked <- true

            for part in events do
                let bytes = utf8.GetBytes part
                context.Response.OutputStream.Write(bytes, 0, bytes.Length)
                context.Response.OutputStream.Flush()
                Thread.Sleep 90

            context.Response.Close()
        with error ->
            fixture.Fail error.Message

            try
                let bytes = utf8.GetBytes(json {| error = {| message = error.Message |} |})
                context.Response.StatusCode <- 400
                context.Response.ContentType <- "application/json"
                context.Response.OutputStream.Write(bytes, 0, bytes.Length)
                context.Response.Close()
            with _ ->
                ()

    let worker =
        Task.Run(fun () ->
            try
                while server.IsListening do
                    let context = server.GetContext()
                    handle context
            with
            | :? HttpListenerException -> ()
            | :? ObjectDisposedException -> ())

    server, worker

let private processInfo app workspace environment command =
    let info = ProcessStartInfo("dotnet")
    info.ArgumentList.Add app
    command |> List.iter info.ArgumentList.Add
    info.WorkingDirectory <- workspace
    info.UseShellExecute <- false

    for name, value in environment do
        info.Environment[name] <- value

    info

let private waitReady data (backend: Process) =
    let address = UnixDomainSocketEndPoint(Path.Combine(data, "clients.socket"))
    let timer = Stopwatch.StartNew()
    let mutable ready = false

    while not ready && timer.Elapsed < TimeSpan.FromSeconds 20.0 do
        require (not backend.HasExited) "The backend exited before opening its socket"

        try
            use connection =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            connection.Connect address
            ready <- true
        with :? SocketException ->
            Thread.Sleep 50

    require ready "The backend did not become ready within 20 seconds"

let private verify app workspace environment output (fixture: Fixture) =
    let info = processInfo app workspace environment [ "open" ]
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    use client = Process.Start info |> nonNull

    let stderr = client.StandardError.ReadToEndAsync()

    try
        use log = new StreamWriter(Path.Combine(output, "client-events.jsonl"), false, utf8)

        let prompts =
            [| "请读取 sample.txt，并用 Markdown 说明其中蓝色星星的数量。"
               "请再查看 sample.txt，重新报告蓝色星星的数量。"
               "请读取 sample.txt，告诉我蓝色星星有几颗。" |]

        let requestPrefix = Guid.NewGuid().ToString("N")
        let mutable firstSession: string option = None

        for round in 0 .. prompts.Length - 1 do
            let requestId = sprintf "sim-objective-%s-%d" requestPrefix (round + 1)
            let sessionSelector = if round = 2 then "simulator-clear" else "simulator"

            let request =
                if round = 1 then
                    json
                        {| kind = "message"
                           id = requestId
                           session_id = firstSession.Value
                           text = prompts[round] |}
                else
                    json
                        {| kind = "message"
                           id = requestId
                           session = sessionSelector
                           text = prompts[round] |}

            let startingStep = fixture.Step
            client.StandardInput.WriteLine request
            client.StandardInput.Flush()

            let timer = Stopwatch.StartNew()
            let mutable acceptedSession: string option = None
            let mutable sawReasoning = false
            let mutable sawPreamble = false
            let mutable sawFinal = false
            let mutable sawIdle = false

            while not (sawFinal && sawIdle) && timer.Elapsed < TimeSpan.FromSeconds 45.0 do
                let remaining = TimeSpan.FromSeconds 45.0 - timer.Elapsed

                let line =
                    client.StandardOutput.ReadLineAsync().WaitAsync(remaining).GetAwaiter().GetResult()
                    |> nonNull

                log.WriteLine line
                log.Flush()
                use parsed = JsonDocument.Parse line
                let item = parsed.RootElement
                let kind = stringField item "kind"

                if kind = "problem" then
                    failwithf "Client problem: %s" (stringField item "text")

                if kind = "accepted" && stringField item "id" = requestId then
                    let session = stringField item "session"
                    require (not (String.IsNullOrWhiteSpace session)) "Admission omitted the Session identity"

                    match round, firstSession with
                    | 0, _ -> firstSession <- Some session
                    | 1, Some prior -> require (session = prior) "The repeat input changed Session identity"
                    | 2, Some prior -> require (session <> prior) "The other conversation reused the prior Session"
                    | _ -> failwith "The first Session was not admitted"

                    acceptedSession <- Some session

                let belongsToRound =
                    acceptedSession
                    |> Option.exists (fun session ->
                        optional item "session" |> Option.exists (fun value -> text value = session))

                if belongsToRound then
                    match kind with
                    | "delta" ->
                        if stringField item "content_kind" = "reasoning" then
                            sawReasoning <- true

                        if (stringField item "text").Contains("open the sample", StringComparison.Ordinal) then
                            sawPreamble <- true
                    | "reply" ->
                        if
                            (stringField item "text").Contains("## Local sample", StringComparison.Ordinal)
                            && (stringField item "text").Contains("three blue stars", StringComparison.Ordinal)
                        then
                            sawFinal <- true
                    | "session" when sawFinal && stringField item "state" = "idle" -> sawIdle <- true
                    | _ -> ()

            require acceptedSession.IsSome (sprintf "Round %d was not admitted" (round + 1))
            require sawReasoning (sprintf "Round %d had no visible reasoning delta" (round + 1))
            require sawPreamble (sprintf "Round %d had no assistant preamble delta" (round + 1))
            require sawFinal (sprintf "Round %d had no final Markdown reply" (round + 1))
            require sawIdle (sprintf "Round %d did not return to idle" (round + 1))

            require
                (fixture.Step = startingStep + 2)
                (sprintf "Round %d did not make exactly two model requests" (round + 1))

        client.StandardInput.Close()
        require (client.WaitForExit 5000) "The JSONL client did not exit"
        require (client.ExitCode = 0) "The JSONL client failed"
        require (fixture.Step = 6) "The three scenarios did not make six model requests"
    finally
        if not client.HasExited then
            client.Kill(true)

        client.WaitForExit(5000) |> ignore
        File.WriteAllText(Path.Combine(output, "client-error.log"), stderr.GetAwaiter().GetResult(), utf8)

let private runSession app headless root output =
    let runtime = Directory.CreateTempSubdirectory("galatea-sim-")

    use runtimeLifetime =
        { new IDisposable with
            member _.Dispose() = runtime.Delete(true) }

    let workspace = Path.Combine(root, "workspace")
    let dataHome = Path.Combine(root, "data")
    let data = Path.Combine(dataHome, "galatea")
    Directory.CreateDirectory workspace |> ignore
    Directory.CreateDirectory data |> ignore
    let sample = Path.Combine(workspace, "sample.txt")

    if not (File.Exists sample) then
        File.WriteAllText(sample, fixtureText, utf8)

    let fixture = Fixture output
    let port = allocatePort ()
    let server, worker = startServer port fixture

    use serverLifetime =
        { new IDisposable with
            member _.Dispose() =
                server.Close()
                require (worker.Wait 5000) "The simulator HTTP worker did not stop" }

    // Keep the Unix socket path short even when artifacts live under a long output root.
    let runtimeData = Path.Combine(runtime.FullName, "data")
    Directory.CreateSymbolicLink(runtimeData, dataHome) |> ignore
    let runtimeAgentDirectory = Path.Combine(runtimeData, "galatea")

    let environment =
        [ "GALATEA_HOME", runtimeAgentDirectory; "GALATEA_SIMULATOR_KEY", "local-only" ]

    File.WriteAllText(
        Path.Combine(data, "config.json"),
        json
            {| model =
                {| kind = "openai-responses"
                   model = "gpt-6-luna"
                   key_env = "GALATEA_SIMULATOR_KEY"
                   base_url = sprintf "http://127.0.0.1:%d/v1" port
                   reasoning_effort = "medium"
                   max_tokens = 1024 |}
               tools = {| local = {| root = workspace |} |}
               limits =
                {| max_attempts = 1
                   attempt_timeout_ms = 30000 |} |},
        utf8
    )

    let info = processInfo app workspace environment [ "serve"; "--idle-exit" ]
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    use backend = Process.Start info |> nonNull
    let stdout = backend.StandardOutput.ReadToEndAsync()
    let stderr = backend.StandardError.ReadToEndAsync()

    try
        waitReady runtimeAgentDirectory backend

        if headless then
            verify app workspace environment output fixture
            printfn "Simulator verified: reasoning, tools, and final Markdown across repeated and distinct sessions."
        else
            printfn
                "Local simulator ready. Send any message to run the sample scenario. Use /sessions to reopen saved conversations, or /clear for a new one."

            let tui = processInfo app workspace environment []
            use client = Process.Start tui |> nonNull
            client.WaitForExit()
            require (client.ExitCode = 0) "The terminal client failed"

        require fixture.Error.IsNone ("Simulator provider failed: " + (fixture.Error |> Option.defaultValue "unknown"))
        0
    finally
        if not backend.HasExited then
            backend.Kill(true)

        backend.WaitForExit(5000) |> ignore

        File.WriteAllText(
            Path.Combine(output, "backend.log"),
            stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult(),
            utf8
        )

let run repo (arguments: string array) =
    let mutable outputRoot: string option = None
    let mutable headless = false
    let mutable index = 0

    while index < arguments.Length do
        match arguments[index] with
        | "--output" when index + 1 < arguments.Length ->
            outputRoot <- Some(Path.GetFullPath(arguments[index + 1]))
            index <- index + 2
        | "--verify" ->
            headless <- true
            index <- index + 1
        | other -> invalidArg "arguments" ("Unknown simulator option: " + other)

    require (OperatingSystem.IsLinux()) "The simulator currently uses Linux XDG isolation"
    let app = Path.Combine(repo, "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll")
    require (File.Exists app) "Build the solution before running the simulator"

    let root =
        outputRoot
        |> Option.defaultWith (fun () -> Path.Combine(Path.GetTempPath(), "galatea-simulator-" + Environment.UserName))

    Directory.CreateDirectory root |> ignore

    // Keep the file after exit: deleting it could let two processes lock different
    // inodes at the same path. The OS releases exclusive access when we exit.
    use owner =
        try
            new FileStream(
                Path.Combine(root, ".simulator-state"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            )
        with :? IOException as error ->
            failwithf "Simulator directory is already in use or cannot be locked: %s (%s)" root error.Message

    let stamp =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Globalization.CultureInfo.InvariantCulture)

    let output = Path.Combine(root, "run-" + stamp + "-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory output |> ignore
    printfn "Simulator data: %s" (Path.Combine(root, "data"))
    printfn "Simulator artifacts: %s" output

    try
        let result = runSession app headless root output
        printfn "Simulator finished. Artifacts: %s" output
        result
    with error ->
        eprintfn "Simulator failed. Artifacts: %s" output
        File.WriteAllText(Path.Combine(output, "error.log"), error.ToString(), utf8)
        reraise ()
