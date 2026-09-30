module Galatea.Eval.LiveScenarios

// This opt-in driver runs a real provider. Keep it outside the ordinary test suite.

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Microsoft.Data.Sqlite

let private pretty = JsonSerializerOptions(WriteIndented = true)
let private utf8 = UTF8Encoding(false)
let mutable private interrupted = false

let private checkInterrupted () =
    if interrupted then
        raise (OperationCanceledException("Live scenario run interrupted"))

let private parsed (text: string) : JsonNode =
    JsonNode.Parse(text)
    |> Option.ofObj
    |> Option.defaultWith (fun () -> failwith "Expected a JSON object")

let private node (value: obj) : JsonNode =
    match value with
    | :? JsonNode as value -> value.DeepClone()
    | _ ->
        JsonSerializer.SerializeToNode(value)
        |> Option.ofObj
        |> Option.defaultWith (fun () -> failwith "Could not serialize JSON value")

let private nullableNode (value: obj | null) : JsonNode | null =
    match value with
    | null -> null
    | value -> node value

let private objectOf (fields: (string * (obj | null)) list) =
    let result = JsonObject()

    for name, value in fields do
        result[name] <- nullableNode value

    result

let private tryProperty (value: JsonNode | null) (name: string) =
    match value with
    | :? JsonObject as value -> value[name] |> Option.ofObj
    | _ -> None

let private property (value: JsonNode) (name: string) =
    tryProperty value name
    |> Option.defaultWith (fun () -> failwithf "Missing JSON field: %s" name)

let private stringProperty (value: JsonNode) (name: string) =
    tryProperty value name |> Option.map (fun found -> found.GetValue<string>())

let private textProperty value name =
    stringProperty value name |> Option.defaultValue ""

let private jsonLine (value: obj) = JsonSerializer.Serialize(value)

let private writeJson path (value: obj) =
    File.WriteAllText(path, JsonSerializer.Serialize(value, pretty) + "\n", utf8)

let private readJson path = parsed (File.ReadAllText(path, utf8))
let private equalJson (a: JsonNode) (b: JsonNode) = JsonNode.DeepEquals(a, b)

let private hashFile path =
    use file = File.OpenRead(path)

    SHA256.HashData(file)
    |> Convert.ToHexString
    |> fun hash -> hash.ToLowerInvariant()

let private startProcess work environment redirectInput arguments =
    let start = ProcessStartInfo("dotnet")
    start.WorkingDirectory <- work
    start.UseShellExecute <- false
    start.RedirectStandardInput <- redirectInput
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for argument in arguments do
        start.ArgumentList.Add(argument)

    for name, value in environment do
        start.Environment[name] <- value

    let child = new Process(StartInfo = start)

    if not (child.Start()) then
        failwithf "Could not start dotnet %s" (String.Join(" ", arguments))

    child

let private stopProcess (child: Process) =
    if not child.HasExited then
        try
            child.Kill(true)
        with :? InvalidOperationException ->
            ()

        child.WaitForExit(5000) |> ignore

let private copyLines (reader: StreamReader) (log: StreamWriter) =
    let thread =
        Thread(
            ThreadStart(fun () ->
                try
                    let mutable line = reader.ReadLine()

                    while not (isNull line) do
                        lock log (fun () -> log.WriteLine(line))
                        line <- reader.ReadLine()
                with :? IOException ->
                    ())
        )

    thread.IsBackground <- true
    thread.Start()
    thread

let private sqlite data =
    let database = Path.Combine(data, "store", "agent.sqlite")
    new SqliteConnection(SqliteConnectionStringBuilder(DataSource = database, Pooling = false).ToString())

let private count (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    Convert.ToInt64(command.ExecuteScalar())

type private Host(directory: string, workspace: string, log: StreamWriter, app: string) as this =
    let events = new BlockingCollection<JsonNode option>()

    let environment =
        [ "XDG_DATA_HOME",
          (Directory.GetParent(directory)
           |> Option.ofObj
           |> Option.defaultWith (fun () -> failwith "Data directory has no parent"))
              .FullName ]

    let mutable backend: Process option = None
    let mutable client: Process option = None
    let mutable backendLog: StreamWriter option = None
    let mutable backendReaders: Thread list = []
    let mutable clientReaders: Thread list = []
    let mutable probe: Socket option = None
    let mutable identity: string option = None
    let mutable serial = 0
    let mutable exchangeCompleted = false
    let mutable closed = false

    let backendProcess () =
        backend |> Option.defaultWith (fun () -> failwith "Backend has not started")

    let clientProcess () =
        client
        |> Option.defaultWith (fun () -> failwith "The open client is not connected")

    let sendSocket (socket: Socket) (bytes: byte array) =
        let mutable sent = 0

        while sent < bytes.Length do
            sent <- sent + socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None)

    let probeBackend () =
        let socketPath = Path.Combine(directory, "clients.socket")
        let timer = Stopwatch.StartNew()
        let mutable ready = false
        let mutable lastError = ""

        while not ready && timer.Elapsed < TimeSpan.FromSeconds(20.0) do
            checkInterrupted ()

            if (backendProcess ()).HasExited then
                failwithf "Backend exited before socket readiness; see %s" (Path.Combine(directory, "host.log"))

            let socket =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            socket.ReceiveTimeout <- 200

            try
                try
                    socket.Connect(UnixDomainSocketEndPoint(socketPath))
                    let requestId = "host-ready-" + Guid.NewGuid().ToString("N")

                    let request =
                        objectOf
                            [ "kind", box "initialize"
                              "id", box requestId
                              "workdir", box (Path.GetFullPath(workspace)) ]

                    sendSocket socket (utf8.GetBytes(jsonLine request + "\n"))
                    let buffer = ResizeArray<byte>()
                    let handshake = Stopwatch.StartNew()
                    let mutable answered = false

                    while not answered
                          && handshake.Elapsed < TimeSpan.FromSeconds(2.0)
                          && timer.Elapsed < TimeSpan.FromSeconds(20.0) do
                        let chunk = Array.zeroCreate<byte> 4096

                        try
                            let received = socket.Receive(chunk)

                            if received = 0 then
                                raise (IOException("Backend closed the readiness connection"))

                            for index in 0 .. received - 1 do
                                buffer.Add(chunk[index])

                            let mutable newline = buffer.IndexOf(byte '\n')

                            while newline >= 0 && not answered do
                                let line = utf8.GetString(buffer.ToArray(), 0, newline)
                                buffer.RemoveRange(0, newline + 1)
                                let event = parsed line

                                if textProperty event "id" = requestId then
                                    match textProperty event "kind" with
                                    | "ready" ->
                                        probe <- Some socket
                                        ready <- true
                                        answered <- true
                                    | "problem" -> failwith (textProperty event "text")
                                    | _ -> ()

                                newline <- buffer.IndexOf(byte '\n')
                        with :? SocketException as error when error.SocketErrorCode = SocketError.TimedOut ->
                            ()

                    if not answered then
                        raise (TimeoutException("Backend did not acknowledge initialization"))
                with
                | :? SocketException as error -> lastError <- error.Message
                | :? IOException as error -> lastError <- error.Message
                | :? TimeoutException as error -> lastError <- error.Message
            finally
                if not ready then
                    socket.Dispose()

            if not ready then
                Thread.Sleep(50)

        if not ready then
            failwithf "Backend socket was not ready within 20 seconds: %s" lastError

    let readClient () =
        let running = clientProcess ()

        let thread =
            Thread(
                ThreadStart(fun () ->
                    try
                        let mutable line = running.StandardOutput.ReadLine()

                        while not (isNull line) do
                            lock log (fun () -> log.WriteLine(line))

                            try
                                events.Add(
                                    Some(
                                        parsed (
                                            line
                                            |> Option.ofObj
                                            |> Option.defaultWith (fun () -> failwith "Missing client output line")
                                        )
                                    )
                                )
                            with _ ->
                                events.Add(
                                    Some(objectOf [ "kind", box "problem"; "text", box "Invalid JSONL from host" ])
                                )

                            line <- running.StandardOutput.ReadLine()
                    with :? IOException ->
                        ()

                    events.Add(None))
            )

        thread.IsBackground <- true
        thread.Start()
        thread

    let takeEvent (timeout: int) =
        let mutable event = None
        if events.TryTake(&event, timeout) then Some event else None

    let waitFor requestId kind timeoutSeconds =
        let timer = Stopwatch.StartNew()
        let mutable found: JsonNode option = None

        while found.IsNone && timer.Elapsed < TimeSpan.FromSeconds(float timeoutSeconds) do
            checkInterrupted ()

            match takeEvent 200 with
            | None when (clientProcess ()).HasExited ->
                failwith "The open client exited before acknowledging its request"
            | None -> ()
            | Some None -> failwith "The open client disconnected before acknowledging its request"
            | Some(Some event) ->
                if textProperty event "kind" = "problem" then
                    failwith (textProperty event "text")

                if textProperty event "kind" = kind && textProperty event "id" = requestId then
                    found <- Some event

        match found with
        | Some event -> event
        | None -> raise (TimeoutException(sprintf "The open client did not receive %s for %s" kind requestId))

    do
        try
            let writer = new StreamWriter(Path.Combine(directory, "host.log"), true, utf8)
            backendLog <- Some writer
            writer.AutoFlush <- true

            let running =
                startProcess workspace environment true [ app; "serve"; "--idle-exit" ]

            backend <- Some running
            running.StandardInput.Close()

            backendReaders <-
                [ copyLines running.StandardOutput writer
                  copyLines running.StandardError writer ]

            probeBackend ()
            let connected = startProcess workspace environment true [ app; "open" ]
            client <- Some connected
            clientReaders <- [ readClient (); copyLines connected.StandardError log ]
            let startupId = "startup-" + Guid.NewGuid().ToString("N")
            this.Send(objectOf [ "kind", box "sessions"; "id", box startupId ])
            waitFor startupId "sessions" 15 |> ignore
            probe |> Option.iter (fun socket -> socket.Dispose())
            probe <- None
        with error ->
            this.Close(true)
            raise error

    member _.Identity = identity

    member _.Send(value: JsonNode) =
        let connected = clientProcess ()

        if connected.HasExited then
            failwith "The open client is not connected"

        connected.StandardInput.WriteLine(jsonLine value)
        connected.StandardInput.Flush()

    member _.Settled() =
        use connection = sqlite directory
        connection.Open()
        let calls = count connection "select count(*) from calls where state <> 'settled'"

        let pending =
            count connection "select count(*) from inputs where useful=1 and consumed_by is null and retired=0"

        calls = 0L && pending = 0L

    member this.Exchange(prompt: string, budget: bool) =
        exchangeCompleted <- false
        serial <- serial + 1
        let requestId = sprintf "user-%d-%d" DateTime.UtcNow.Ticks serial

        this.Send(
            objectOf
                [ "kind", box "message"
                  "id", box requestId
                  "session", box "main"
                  "text", box prompt ]
        )

        let replies = ResizeArray<string>()
        let timer = Stopwatch.StartNew()
        let mutable admitted = false
        let mutable done_ = false

        while not done_ && timer.Elapsed < TimeSpan.FromSeconds(180.0) do
            checkInterrupted ()

            match takeEvent 200 with
            | None ->
                if (clientProcess ()).HasExited then
                    failwith "The open client exited before finishing the request"

                if replies.Count > 0 && this.Settled() then
                    done_ <- true
            | Some None -> failwith "The open client disconnected before finishing the request"
            | Some(Some event) ->
                let kind = textProperty event "kind"

                if kind = "accepted" && textProperty event "id" = requestId then
                    admitted <- true

                    identity <-
                        Some(
                            stringProperty event "session"
                            |> Option.defaultWith (fun () -> failwith "Accepted receipt omitted session identity")
                        )

                    if budget then
                        this.Send(
                            objectOf
                                [ "kind", box "control"
                                  "id", box (requestId + "-budget")
                                  "session", box "main"
                                  "control", box "budget"
                                  "tokens", box 60000 ]
                        )

                if kind = "problem" then
                    failwith (textProperty event "text")

                if kind = "call" && textProperty event "state" = "blocked" then
                    failwith (stringProperty event "problem" |> Option.defaultValue "Blocked Call")

                if admitted && kind = "session" && textProperty event "state" = "paused" then
                    failwith "Session paused before completion, possibly at its budget"

                if admitted && kind = "reply" then
                    replies.Add(textProperty event "text")

        if not done_ then
            raise (TimeoutException("User request exceeded 180 seconds"))

        exchangeCompleted <- true

        objectOf
            [ "prompt", box prompt
              "replies", box replies
              "seconds", box (Math.Round(timer.Elapsed.TotalSeconds, 2))
              "session", box (identity |> Option.toObj) ]

    member _.Close(force: bool) =
        if not closed then
            closed <- true

            match client with
            | Some connected ->
                if not connected.HasExited then
                    try
                        connected.StandardInput.Close()
                    with :? IOException ->
                        ()

                    if not (connected.WaitForExit(10000)) then
                        stopProcess connected

                for reader in clientReaders do
                    reader.Join(5000) |> ignore

                connected.Dispose()
            | None -> ()

            probe |> Option.iter (fun socket -> socket.Dispose())
            let expectedIdleExit = not force && exchangeCompleted
            let mutable idleExitTimedOut = false
            let mutable terminatedByUs = false
            let mutable backendResult: int option = None

            match backend with
            | Some running ->
                if expectedIdleExit && not running.HasExited && not (running.WaitForExit(15000)) then
                    idleExitTimedOut <- true

                if not running.HasExited then
                    terminatedByUs <- true
                    stopProcess running

                backendResult <- Some running.ExitCode

                for reader in backendReaders do
                    reader.Join(5000) |> ignore

                running.Dispose()
            | None -> ()

            backendLog |> Option.iter (fun writer -> writer.Dispose())

            if not force && idleExitTimedOut then
                raise (
                    TimeoutException(
                        sprintf "Backend did not reach idle exit; see %s" (Path.Combine(directory, "host.log"))
                    )
                )

            if
                not force
                && backendResult.IsSome
                && backendResult.Value <> 0
                && (expectedIdleExit || not terminatedByUs)
            then
                failwithf "Backend exited with %d; see %s" backendResult.Value (Path.Combine(directory, "host.log"))

let private prepare root name model =
    let work = Path.Combine(root, name, "workspace")
    let data = Path.Combine(root, name, "data", "galatea")
    Directory.CreateDirectory(work) |> ignore
    Directory.CreateDirectory(data) |> ignore

    writeJson
        (Path.Combine(data, "config.json"))
        (objectOf
            [ "model",
              box (
                  objectOf
                      [ "kind", box "openai-responses"
                        "model", box model
                        "key_env", box "OPENAI_API_KEY"
                        "max_tokens", box 2048
                        "reasoning_effort", box "low" ]
              )
              "tools", box (objectOf [ "local", box (objectOf [ "root", box work ]) ])
              "limits",
              box (
                  objectOf
                      [ "max_attempts", box 1
                        "max_output_repairs", box 1
                        "attempt_timeout_ms", box 60000 ]
              ) ])

    work, data

// Counts describe durable Attempts, not confirmed HTTP dispatches. Initial token
// reservations are overwritten by reported usage and cannot be reconstructed.
let summarizeUsage data =
    use connection = sqlite data
    connection.Open()

    let result =
        objectOf
            [ "input_tokens", box 0L
              "output_tokens", box 0L
              "cached_input_tokens", box 0L
              "cache_write_tokens", box 0L
              "unknown_usage_attempts", box 0
              "unknown_cached_input_attempts", box 0
              "unknown_cache_write_attempts", box 0
              "model_attempts", box 0
              "model_request_attempts", box 0
              "response_attempts", box 0
              "assessment_attempts", box 0
              "compaction_attempts", box 0
              "unknown_model_purpose_attempts", box 0
              "tokens_charged", box 0L
              "unknown_usage_charged_tokens", box 0L
              "initial_reserved_tokens", null
              "actual_tokens", null
              "cost", null ]

    use calls = connection.CreateCommand()
    calls.CommandText <- "select kind,state,count(*) from calls group by kind,state"
    use reader = calls.ExecuteReader()
    let rows = JsonArray()

    while reader.Read() do
        rows.Add(
            node
                [| box (reader.GetString(0))
                   box (reader.GetString(1))
                   box (reader.GetInt64(2)) |]
        )

    result["calls"] <- rows
    reader.Close()

    result["tool_check_calls"] <-
        node (
            count connection "select count(*) from calls where kind='tool' and json_extract(metadata,'$.name')='check'"
        )

    result["tool_check_attempts"] <-
        node (
            count
                connection
                "select count(*) from attempts a join calls c on c.id=a.call_id where c.kind='tool' and json_extract(c.metadata,'$.name')='check'"
        )

    use attempts = connection.CreateCommand()

    attempts.CommandText <-
        "select a.metadata,a.purpose,a.charge from attempts a join calls c on c.id=a.call_id where c.kind='model'"

    use attemptReader = attempts.ExecuteReader()

    let add (name: string) amount =
        result[name] <- node ((property result name).GetValue<int64>() + amount)

    let increment (name: string) =
        result[name] <- node ((property result name).GetValue<int>() + 1)

    let number (value: JsonNode | null) name =
        tryProperty value name |> Option.map (fun found -> found.GetValue<int64>())

    while attemptReader.Read() do
        increment "model_attempts"

        if attemptReader.IsDBNull(1) then
            increment "unknown_model_purpose_attempts"
        else
            increment "model_request_attempts"

            match attemptReader.GetString(1) with
            | "respond" -> increment "response_attempts"
            | "assess" -> increment "assessment_attempts"
            | "compact" -> increment "compaction_attempts"
            | purpose -> failwithf "Unknown model purpose: %s" purpose

        let charge = attemptReader.GetInt64(2)
        add "tokens_charged" charge
        let metadata = parsed (attemptReader.GetString(0))
        let recorded = tryProperty metadata "usage" |> Option.toObj

        match number recorded "cacheReadTokens" with
        | Some amount -> add "cached_input_tokens" amount
        | None -> increment "unknown_cached_input_attempts"

        match number recorded "cacheWriteTokens" with
        | Some amount -> add "cache_write_tokens" amount
        | None -> increment "unknown_cache_write_attempts"

        let input = number recorded "inputTokens"
        let output = number recorded "outputTokens"
        input |> Option.iter (add "input_tokens")
        output |> Option.iter (add "output_tokens")

        if input.IsNone || output.IsNone then
            increment "unknown_usage_attempts"
            add "unknown_usage_charged_tokens" charge

    if (property result "unknown_usage_attempts").GetValue<int>() = 0 then
        result["actual_tokens"] <-
            node (
                (property result "input_tokens").GetValue<int64>()
                + (property result "output_tokens").GetValue<int64>()
            )

    result

type private Order =
    { id: string
      customer: string
      quantity: int
      unit_price_cents: int
      status: string }

let private ordersScenario root model app =
    let work, data = prepare root "orders" model
    let scenario = Path.Combine(root, "orders")
    let source = Path.Combine(work, "orders.json")
    let report = Path.Combine(work, "report.json")

    let original =
        [| { id = "A1"
             customer = "Alice"
             quantity = 2
             unit_price_cents = 1200
             status = "paid" }
           { id = "A2"
             customer = "Bob"
             quantity = 3
             unit_price_cents = 300
             status = "paid" }
           { id = "A3"
             customer = "Alice"
             quantity = 1
             unit_price_cents = 1200
             status = "cancelled" }
           { id = "A4"
             customer = "Chen"
             quantity = 1
             unit_price_cents = 5000
             status = "paid" }
           { id = "A5"
             customer = "Bob"
             quantity = 2
             unit_price_cents = 300
             status = "refunded" } |]

    writeJson source original
    writeJson (Path.Combine(scenario, "fixture.json")) original
    let rounds = ResizeArray<JsonObject>()
    let checks = ResizeArray<JsonObject>()

    let addCheck name passed extra =
        checks.Add(objectOf ([ "name", box name; "passed", box passed ] @ extra))

    let grade name expected =
        let actual = readJson report
        addCheck name (equalJson actual expected) [ "expected", box expected; "actual", box actual ]
        writeJson (Path.Combine(scenario, name + ".json")) actual

    use log = new StreamWriter(Path.Combine(scenario, "events.jsonl"), false, utf8)
    log.AutoFlush <- true
    let mutable session = None
    let first = new Host(data, work, log, app)

    try
        rounds.Add(
            first.Exchange(
                "请读取工作目录中的 orders.json，帮我生成订单统计 report.json，只统计 status 为 paid 的订单。金额单位为分。文件格式为 {\"order_count\":整数,\"units\":整数,\"total_cents\":整数}。不要改源数据；实际写入文件并重新读取核对，完成后用中文简短说明。",
                true
            )
        )

        grade "initial" (objectOf [ "order_count", box 3; "units", box 6; "total_cents", box 8300 ])
        addCheck "initial_source_unchanged" (equalJson (readJson source) (node original)) []

        rounds.Add(
            first.Exchange(
                "A2 发生了整单退款，请把源文件对应订单的状态改成 refunded，并按刚才的口径更新报告。报告还要增加 by_customer 字段，值是客户姓名到该客户金额合计的 JSON 对象；其他字段保留。重新读取核对结果。",
                false
            )
        )

        grade
            "refund"
            (objectOf
                [ "order_count", box 2
                  "units", box 3
                  "total_cents", box 7400
                  "by_customer", box (objectOf [ "Alice", box 2400; "Chen", box 5000 ]) ])

        let revised =
            original
            |> Array.map (fun order ->
                if order.id = "A2" then
                    { order with status = "refunded" }
                else
                    order)

        addCheck "refund_source" (equalJson (readJson source) (node revised)) []
        session <- first.Identity
    finally
        first.Close(false)

    let second = new Host(data, work, log, app)

    try
        rounds.Add(
            second.Exchange(
                "新增订单 A6：customer 为 Dora，quantity 为 3，unit_price_cents 为 1200，status 为 paid。请加入源文件，沿用我们之前约定的统计口径和完整报告格式更新报告，再读取核对。",
                false
            )
        )

        addCheck "same_session_after_restart" (second.Identity = session) []

        grade
            "restart"
            (objectOf
                [ "order_count", box 3
                  "units", box 6
                  "total_cents", box 11000
                  "by_customer", box (objectOf [ "Alice", box 2400; "Chen", box 5000; "Dora", box 3600 ]) ])

        let revised =
            original
            |> Array.map (fun order ->
                if order.id = "A2" then
                    { order with status = "refunded" }
                else
                    order)

        let expected =
            Array.append
                revised
                [| { id = "A6"
                     customer = "Dora"
                     quantity = 3
                     unit_price_cents = 1200
                     status = "paid" } |]

        addCheck "restart_source" (equalJson (readJson source) (node expected)) []

        let answer =
            second.Exchange("回顾我们之前的对话：我最初要求只统计哪种状态？后来明确要求退款的是哪单？不要调用工具，只回复 状态,订单号。", false)

        rounds.Add(answer)
        let replies = property answer "replies" :?> JsonArray

        let text =
            replies
            |> Seq.map (fun item ->
                (item
                 |> Option.ofObj
                 |> Option.defaultWith (fun () -> failwith "Null reply text"))
                    .GetValue<string>())
            |> String.concat ""
            |> fun value -> value.Replace(" ", "").Replace("，", ",")

        addCheck "conversation_recall" (text.Contains("paid,A2", StringComparison.Ordinal)) []
    finally
        second.Close(false)

    objectOf
        [ "passed", box (checks |> Seq.forall (fun check -> (property check "passed").GetValue<bool>()))
          "checks", box checks
          "rounds", box rounds
          "usage", box (summarizeUsage data) ]

let private runFsi work driver log =
    use child = startProcess work [] false [ "fsi"; "--exec"; driver ]
    let stdout = child.StandardOutput.ReadToEndAsync()
    let stderr = child.StandardError.ReadToEndAsync()

    if not (child.WaitForExit(30000)) then
        stopProcess child
        failwithf "%s: independent F# checks timed out" (Path.GetFileNameWithoutExtension(driver))

    File.WriteAllText(log, stdout.Result + stderr.Result, utf8)

    if child.ExitCode <> 0 then
        failwithf "%s: independent F# checks failed" (Path.GetFileNameWithoutExtension(driver))

let private pricingScenario root model app =
    let work, data = prepare root "pricing" model
    let scenario = Path.Combine(root, "pricing")
    let source = Path.Combine(work, "Pricing.fsx")
    let fixture = "let total prices = List.sum prices / float prices.Length\n"
    let readme = "Pricing.total should return the sum; an empty list returns 0.0.\n"
    File.WriteAllText(source, fixture, utf8)
    File.WriteAllText(Path.Combine(work, "README.md"), readme, utf8)
    File.WriteAllText(Path.Combine(scenario, "fixture.fsx"), fixture, utf8)
    let rounds = ResizeArray<JsonObject>()

    let grade name extra =
        let driver = Path.Combine(scenario, name + ".fsx")

        let script =
            "#load "
            + JsonSerializer.Serialize(source)
            + "\n"
            + "for values, expected in [ [], 0.0; [2.5], 2.5; [1.0; 2.0; -0.5], 2.5 ] do\n"
            + "    if Pricing.total values <> expected then failwith \"Incorrect total\"\n"
            + extra

        File.WriteAllText(driver, script, utf8)
        runFsi work driver (Path.Combine(scenario, name + ".log"))

    use log = new StreamWriter(Path.Combine(scenario, "events.jsonl"), false, utf8)
    log.AutoFlush <- true
    let host = new Host(data, work, log, app)

    try
        rounds.Add(
            host.Exchange(
                "请检查 README.md 和 Pricing.fsx，修复 total 的实现，使之符合 README 的要求，保留函数名。实际修改文件并重新读取确认，简要解释问题。当前没有 shell 工具，不要声称运行了测试。",
                true
            )
        )

        grade "fix" ""

        rounds.Add(
            host.Exchange(
                "保留刚才修复的 total，再增加 totalAfterDiscount discountRate prices，表示先求总价，再打折。discountRate 是 0 到 1 的 float，0.1 表示减去 10%。越界值应抛出 ArgumentException。请更新 Pricing.fsx，并保持 README 不变；不要声称运行了测试。",
                false
            )
        )

        grade
            "discount"
            ("if abs (Pricing.totalAfterDiscount 0.1 [10.0; 20.0] - 27.0) > 1e-9 then failwith \"Discount mismatch\"\n"
             + "if Pricing.totalAfterDiscount 0.5 [] <> 0.0 then failwith \"Empty mismatch\"\n"
             + "for rate in [-0.1; 1.1] do\n"
             + "    let rejected = try Pricing.totalAfterDiscount rate [10.0] |> ignore; false with :? System.ArgumentException -> true\n"
             + "    if not rejected then failwith \"Missing validation\"\n")

        if File.ReadAllText(Path.Combine(work, "README.md"), utf8) <> readme then
            failwith "README changed"
    finally
        host.Close(false)

    objectOf [ "passed", box true; "rounds", box rounds; "usage", box (summarizeUsage data) ]

let private parseArguments (arguments: string array) =
    let mutable output: string option = None
    let mutable model = "gpt-6-luna"
    let mutable index = 0

    while index < arguments.Length do
        match arguments[index] with
        | "--output" when index + 1 < arguments.Length ->
            output <- Some arguments[index + 1]
            index <- index + 2
        | "--model" when index + 1 < arguments.Length ->
            model <- arguments[index + 1]
            index <- index + 2
        | argument -> invalidArg "arguments" ("Unknown or incomplete argument: " + argument)

    match output with
    | Some path -> Path.GetFullPath(path), model
    | None -> invalidArg "arguments" "--output is required"

let run (repo: string) (arguments: string array) =
    try
        let output, model = parseArguments arguments

        let key =
            Environment.GetEnvironmentVariable("OPENAI_API_KEY")
            |> Option.ofObj
            |> Option.defaultValue ""

        if String.IsNullOrWhiteSpace(key) then
            invalidArg "OPENAI_API_KEY" "OPENAI_API_KEY is required"

        let app =
            Path.Combine(repo, "src", "Galatea.App", "bin", "Debug", "net10.0", "Galatea.App.dll")

        if not (File.Exists(app)) then
            invalidArg "app" "Build Galatea.App first"

        if not (OperatingSystem.IsLinux()) then
            invalidArg "platform" "This runner uses Linux XDG isolation"

        if Directory.Exists(output) || File.Exists(output) then
            invalidArg "output" "Output directory already exists"

        Directory.CreateDirectory(output) |> ignore

        let revision =
            let git = ProcessStartInfo("git")
            git.WorkingDirectory <- repo
            git.UseShellExecute <- false
            git.RedirectStandardOutput <- true
            git.ArgumentList.Add("rev-parse")
            git.ArgumentList.Add("HEAD")

            use child =
                Process.Start(git)
                |> Option.ofObj
                |> Option.defaultWith (fun () -> failwith "Could not start git")

            let value = child.StandardOutput.ReadToEnd().Trim()
            child.WaitForExit()

            if child.ExitCode <> 0 then
                failwith "git rev-parse HEAD failed"

            value

        let runner = Path.Combine(repo, "eval", "Galatea.Eval", "LiveScenarios.fs")

        let summary =
            objectOf
                [ "model", box model
                  "reasoning_effort", box "low"
                  "trials_per_scenario", box 1
                  "revision", box revision
                  "app_sha256", box (hashFile app)
                  "runner_sha256", box (hashFile runner)
                  "scenarios", box (JsonObject()) ]

        let scenarios = property summary "scenarios" :?> JsonObject
        let timer = Stopwatch.StartNew()

        let redact (message: string) =
            message.Replace(key, "[redacted]", StringComparison.Ordinal)

        interrupted <- false

        let cancelHandler =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                interrupted <- true)

        Console.CancelKeyPress.AddHandler(cancelHandler)

        try
            try
                for name, scenario in [ "orders", ordersScenario; "pricing", pricingScenario ] do
                    checkInterrupted ()
                    printfn "Running %s" name

                    try
                        scenarios[name] <- scenario output model app
                    with error ->
                        checkInterrupted ()
                        let failed = objectOf [ "passed", box false; "failure", box (redact error.Message) ]
                        let data = Path.Combine(output, name, "data", "galatea")

                        if File.Exists(Path.Combine(data, "store", "agent.sqlite")) then
                            try
                                failed["usage"] <- summarizeUsage data
                            with _ ->
                                ()

                        scenarios[name] <- failed

                    printfn
                        "%s %s"
                        name
                        (if (property (property scenarios name) "passed").GetValue<bool>() then
                             "passed"
                         else
                             "failed")

                summary["passed"] <-
                    node (
                        scenarios
                        |> Seq.forall (fun entry -> (property (property scenarios entry.Key) "passed").GetValue<bool>())
                    )
            with error ->
                summary["passed"] <- node false
                summary["failure"] <- node (redact error.Message)
        finally
            Console.CancelKeyPress.RemoveHandler(cancelHandler)
            summary["elapsed_seconds"] <- node (Math.Round(timer.Elapsed.TotalSeconds, 2))
            writeJson (Path.Combine(output, "summary.json")) summary

        printfn "%s" (JsonSerializer.Serialize(summary, pretty))

        if (property summary "passed").GetValue<bool>() then
            0
        else
            1
    with error ->
        eprintfn "Live scenario setup failed: %s" error.Message
        2
