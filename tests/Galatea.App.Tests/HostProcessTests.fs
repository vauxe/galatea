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
open Galatea.Runtime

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
    // procfs can lose the process after opening stat but before reading it.
    | :? IOException when not (Directory.Exists(Path.GetDirectoryName path)) -> false

let private start dataDirectory work arguments =
    let info =
        ProcessStartInfo("dotnet", WorkingDirectory = work, UseShellExecute = false)

    info.ArgumentList.Add(typeof<HostConfiguration>.Assembly.Location)
    arguments |> List.iter info.ArgumentList.Add
    info.Environment["GALATEA_HOME"] <- dataDirectory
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

    member this.MessageIn id selector message directory =
        this.Send
            {| kind = "message"
               id = id
               session = selector
               workdir = directory
               text = message |}

        let receipt = this.Until(hasId id)
        Expect.equal (text "kind" receipt) "accepted" (receipt.GetRawText())
        receipt

    member this.Message id selector message = this.MessageIn id selector message work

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

type private Provider(?shellCommand: string) =
    let listener = new HttpListener()
    let stop = new CancellationTokenSource()

    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let requests = ConcurrentQueue<string>()
    let handlers = ResizeArray<Task>()
    let mutable timerSent = 0
    let mutable shellSent = 0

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
                if shellCommand.IsSome && Interlocked.CompareExchange(&shellSent, 1, 0) = 0 then
                    [| JsonSerializer.SerializeToElement
                           {| ``type`` = "function_call"
                              call_id = "shell-start"
                              name = "shell"
                              arguments =
                               JsonSerializer.Serialize
                                   {| operation = "run"
                                      command = shellCommand.Value
                                      wait_ms = 0 |} |} |]
                elif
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

            try
                context.Response.ContentType <- "application/json"
                context.Response.ContentLength64 <- int64 bytes.Length
                do! context.Response.OutputStream.WriteAsync(bytes.AsMemory(), stop.Token)
                context.Response.Close()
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

            try
                Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
            with :? OperationCanceledException when stop.IsCancellationRequested ->
                ()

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

let private configure data (provider: Provider) =
    Directory.CreateDirectory data |> ignore

    File.WriteAllText(
        Path.Combine(data, "config.json"),
        JsonSerializer.Serialize
            {| model =
                {| kind = "openai-responses"
                   model = "fixture"
                   key_env = "GALATEA_FIXTURE_KEY"
                   capabilities = {| websockets = false |}
                   max_tokens = 1024
                   base_url = $"http://127.0.0.1:%d{provider.Port}/v1" |} |}
    )

let private withDirectory action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-host-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private command data work arguments =
    use child = start data work arguments
    let output = child.StandardOutput.ReadToEndAsync()
    let errors = child.StandardError.ReadToEndAsync()
    child.StandardInput.Close()

    try
        Expect.isTrue (child.WaitForExit 10000) "command exits promptly"
        child.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult()
    finally
        if not child.HasExited then
            child.Kill(true)
            child.WaitForExit()

let private stopHost (child: Process) =
    if not child.HasExited then
        kill (child.Id, 15) |> ignore

        if not (child.WaitForExit 10000) then
            child.Kill(true)
            child.WaitForExit()
            failtest "foreground shutdown did not complete"

let private mcpFixtureScript =
    """#!/bin/sh
if [ -n "$3" ]; then
  /usr/bin/setsid /bin/sh -c 'printf "%s\n" "$$" > "$1"; exec sleep 30' galatea-mcp-child "$3" </dev/null >/dev/null 2>&1 &
  while [ ! -s "$3" ]; do sleep 0.01; done
fi
printf '%s\n' "$$" > "$1"
mode="$2"
while IFS= read -r line; do
  id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p')
  case "$line" in
    *'"initialize"'*)
      if [ "$mode" = wait ]; then read -r ignored; exit 0; fi
      version=2025-11-25
      if [ "$mode" = bad ]; then version=unsupported; fi
      printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":"%s","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}}\n' "$id" "$version"
      ;;
    *'"tools/list"'*)
      printf '{"jsonrpc":"2.0","id":%s,"result":{"tools":[]}}\n' "$id"
      if [ "$mode" = busy ]; then sleep 30; fi
      ;;
  esac
done
"""

let tests =
    testList
        "host processes"
        [ testList
              "integration"
              [ testCase "CLI guidance help does not initialize application data"
                <| fun () ->
                    withDirectory (fun root ->
                        let data = Path.Combine(root, "not-created")

                        for arguments in [ [ "--help" ]; [ "-h" ]; [ "help" ]; [ "auth" ]; [ "auth"; "--help" ] ] do
                            let code, output, errors = command data root arguments
                            Expect.equal code 0 errors
                            Expect.stringContains output "GALATEA_HOME" "help explains the configuration boundary"
                            Expect.stringContains output "consent" "authentication actions are discoverable"
                            Expect.isFalse (Directory.Exists data) "help creates no configuration or store")

                testCase "CLI guidance identifies configuration failures before starting a host"
                <| fun () ->
                    withDirectory (fun root ->
                        let config = Path.Combine(root, "config.json")
                        let invalid = "{invalid configuration"
                        File.WriteAllText(config, invalid)

                        for arguments in [ [ "serve" ]; [ "auth"; "status" ] ] do
                            let code, output, errors = command root root arguments
                            Expect.equal code 2 "invalid configuration refuses startup"
                            Expect.isEmpty output "errors do not enter machine-readable output"
                            Expect.stringContains errors config "error identifies the selected configuration"
                            Expect.stringContains errors "Fix this file" "error explains recovery"

                            Expect.isFalse
                                (File.Exists(Path.Combine(root, "backend.json")))
                                "no ready host is published"

                        Expect.equal
                            (File.ReadAllText config)
                            invalid
                            "diagnostics do not replace broken configuration")

                testCase "CLI guidance preserves explicit registration selection and does not expose tokens"
                <| fun () ->
                    withDirectory (fun root ->
                        let selected = Path.Combine(root, "selected account.json")
                        let defaultPath = Path.Combine(root, "chatgpt", "default.json")

                        let tokens: ChatGptOAuth.Tokens =
                            { accessToken = "fixture-secret-access"
                              refreshToken = Some "fixture-secret-refresh"
                              idToken = "fixture-secret-id"
                              expiresAt = DateTimeOffset.UtcNow.AddHours 1.
                              scopes = [ ChatGptOAuth.permission ] }

                        let registration: ChatGptOAuth.Registration =
                            { clientId = "oaiapp_fixture"
                              subject = "fixture-subject"
                              email = None
                              tokens = Some tokens }

                        ChatGptCredentials.write defaultPath registration
                        let original = File.ReadAllBytes defaultPath

                        for credentials, state, nextAction in
                            [ None, "Signed out", "login"
                              Some { tokens with scopes = [] }, "disabled", "consent"
                              Some
                                  { tokens with
                                      expiresAt = DateTimeOffset.UtcNow.AddHours -1.
                                      refreshToken = None },
                              "expired",
                              "login" ] do
                            ChatGptCredentials.write
                                selected
                                { registration with
                                    tokens = credentials }

                            let code, output, errors = command root root [ "auth"; "status"; selected ]
                            Expect.equal code 0 errors
                            Expect.stringContains output state "status distinguishes the credential state"

                            Expect.stringContains
                                output
                                ("galatea auth " + nextAction)
                                "status provides the correct next action"

                            Expect.stringContains output selected "follow-up keeps the selected registration"
                            Expect.stringContains errors selected "command identifies the selected registration"

                            Expect.isFalse
                                ((output + errors).Contains "fixture-secret")
                                "credentials stay out of diagnostics"

                        Expect.sequenceEqual
                            (File.ReadAllBytes defaultPath)
                            original
                            "another registration is untouched")

                testCase "CLI status waits for credential transactions before diagnosing interrupted refreshes"
                <| fun () ->
                    for completed in [ true; false ] do
                        withDirectory (fun root ->
                            let path = Path.Combine(root, "account.json")
                            let marker = path + ".refreshing"

                            let tokens: ChatGptOAuth.Tokens =
                                { accessToken = "fixture-access"
                                  refreshToken = Some "fixture-refresh"
                                  idToken = "fixture-id"
                                  expiresAt = DateTimeOffset.UtcNow.AddHours -1.
                                  scopes = [ ChatGptOAuth.permission ] }

                            let registration: ChatGptOAuth.Registration =
                                { clientId = "oaiapp_fixture"
                                  subject = "fixture-subject"
                                  email = None
                                  tokens = Some tokens }

                            ChatGptCredentials.write path registration

                            use held =
                                ChatGptCredentials.acquire path CancellationToken.None
                                |> _.GetAwaiter().GetResult()

                            ChatGptCredentials.writeText marker "Refresh in progress."
                            use child = start root root [ "auth"; "status"; path ]
                            let output = child.StandardOutput.ReadToEndAsync()
                            child.StandardInput.Close()

                            try
                                let announced =
                                    child.StandardError
                                        .ReadLineAsync()
                                        .WaitAsync(TimeSpan.FromSeconds 5.)
                                        .GetAwaiter()
                                        .GetResult()

                                Expect.stringContains (nonNull announced) path "the status command has started"
                                let errors = child.StandardError.ReadToEndAsync()
                                Expect.isFalse (child.WaitForExit 500) "status waits for the credential lock"

                                if completed then
                                    ChatGptCredentials.write
                                        path
                                        { registration with
                                            email = Some "refreshed@example.test"
                                            tokens =
                                                Some
                                                    { tokens with
                                                        expiresAt = DateTimeOffset.UtcNow.AddHours 1. } }

                                    File.Delete marker

                                let saved = File.ReadAllBytes path
                                held.Dispose()

                                Expect.isTrue
                                    (child.WaitForExit 10000)
                                    "status completes after the transaction releases its lock"

                                Expect.equal child.ExitCode 0 (errors.GetAwaiter().GetResult())
                                let text = output.GetAwaiter().GetResult()

                                if completed then
                                    Expect.stringContains
                                        text
                                        "refreshed@example.test"
                                        "status reads the committed registration"

                                    Expect.isFalse
                                        (text.Contains "interrupted")
                                        "a completed refresh needs no recovery"

                                    Expect.isFalse (text.Contains "expired") "status reads the committed token expiry"
                                else
                                    Expect.stringContains
                                        text
                                        "refresh was interrupted"
                                        "an abandoned journal requires recovery"

                                    Expect.stringContains text "galatea auth login" "status explains recovery"

                                Expect.sequenceEqual
                                    (File.ReadAllBytes path)
                                    saved
                                    "status does not change credentials"

                                Expect.equal
                                    (File.Exists marker)
                                    (not completed)
                                    "status does not clear recovery evidence"
                            finally
                                if not child.HasExited then
                                    child.Kill(true)
                                    child.WaitForExit())

                testCase "CLI guidance formats authentication failures without exception internals"
                <| fun () ->
                    withDirectory (fun root ->
                        let missing = Path.Combine(root, "missing-account.json")
                        let code, output, errors = command root root [ "auth"; "models"; missing ]
                        Expect.equal code 2 "missing credentials fail without a provider request"
                        Expect.isEmpty output "failed discovery emits no model rows"
                        Expect.stringContains errors missing "failure identifies the registration"
                        Expect.stringContains errors "galatea auth login" "failure explains recovery"
                        Expect.isFalse (errors.Contains "kind =") "structured errors are rendered for users"
                        Expect.isFalse (errors.Contains "NotStarted") "execution evidence is not a CLI instruction")

                testCase "MCP setup failure and cancellation close all started mount processes"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process regression"

                    for mode in [ "bad"; "wait" ] do
                        withDirectory (fun root ->
                            let data = Path.Combine(root, "data")
                            Directory.CreateDirectory data |> ignore
                            let fixture = Path.Combine(root, "mcp.sh")
                            File.WriteAllText(fixture, mcpFixtureScript)
                            let owners = [ Path.Combine(root, "first.pid"); Path.Combine(root, "second.pid") ]

                            let mounts =
                                List.zip [ "first", "good"; "second", mode ] owners
                                |> List.map (fun ((prefix, mode), pid) ->
                                    {| prefix = prefix
                                       required = true
                                       command = "/bin/sh"
                                       args = [ fixture; pid; mode; pid + ".escaped" ]
                                       discovery_timeout_ms = 30_000 |})

                            File.WriteAllText(
                                Path.Combine(data, "config.json"),
                                JsonSerializer.Serialize
                                    {| model = {| kind = "stub" |}
                                       mcp = mounts |}
                            )

                            use host = start data root [ "serve" ]
                            let errors = host.StandardError.ReadToEndAsync()
                            let output = host.StandardOutput.ReadToEndAsync()
                            let identities = ResizeArray<int * int64>()

                            try
                                for owner in (owners |> List.collect (fun path -> [ path; path + ".escaped" ])) do
                                    waitUntil "MCP process startup" (fun () ->
                                        (File.Exists owner && File.ReadAllText(owner).Trim().Length > 0)
                                        || host.HasExited)

                                    Expect.isTrue
                                        (File.Exists owner)
                                        (errors.IsCompleted
                                         |> fun doneReading ->
                                             if doneReading then
                                                 errors.Result
                                             else
                                                 "MCP PID was not written")

                                    let pid = Int32.Parse(File.ReadAllText(owner).Trim())

                                    Expect.isGreaterThan pid 1 "fixture process identity is positive"
                                    Expect.notEqual pid host.Id "the fixture cannot name its host"
                                    Expect.notEqual pid Environment.ProcessId "the fixture cannot name the test runner"

                                    if alive pid then
                                        try
                                            use child = Process.GetProcessById pid
                                            identities.Add(pid, child.StartTime.ToUniversalTime().Ticks)
                                        with :? ArgumentException ->
                                            ()

                                if mode = "wait" then
                                    stopHost host
                                else
                                    Expect.isTrue (host.WaitForExit 10000) "failed startup exits"

                                let error = errors.GetAwaiter().GetResult()
                                Expect.equal host.ExitCode (if mode = "wait" then 0 else 2) error

                                if mode = "bad" then
                                    Expect.stringContains error "protocol version" "the setup failure survives cleanup"

                                for owner in (owners |> List.collect (fun path -> [ path; path + ".escaped" ])) do
                                    let pid = Int32.Parse(File.ReadAllText(owner).Trim())
                                    Expect.isFalse (alive pid) "every started mount process exits"

                                Expect.isFalse
                                    (File.Exists(Path.Combine(data, "backend.json")))
                                    "failed or cancelled setup never publishes a host"

                                output.GetAwaiter().GetResult() |> ignore
                            finally
                                if not host.HasExited then
                                    host.Kill(true)
                                    host.WaitForExit()

                                for pid, started in identities do
                                    try
                                        use child = Process.GetProcessById pid

                                        if
                                            not child.HasExited && child.StartTime.ToUniversalTime().Ticks = started
                                        then
                                            child.Kill(true)
                                            child.WaitForExit(2000) |> ignore
                                    with :? ArgumentException ->
                                        ())
                testCase "optional MCP setup failure leaves local Sessions available"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process regression"

                    withDirectory (fun root ->
                        let data = Path.Combine(root, "data")
                        Directory.CreateDirectory data |> ignore
                        let fixture = Path.Combine(root, "optional-mcp.sh")
                        let owner = Path.Combine(root, "optional.pid")
                        File.WriteAllText(fixture, mcpFixtureScript)

                        File.WriteAllText(
                            Path.Combine(data, "config.json"),
                            JsonSerializer.Serialize
                                {| model = {| kind = "stub" |}
                                   mcp =
                                    [ {| prefix = "offline"
                                         required = false
                                         command = "/bin/sh"
                                         args = [ fixture; owner; "bad"; owner + ".escaped" ]
                                         discovery_timeout_ms = 1000 |} ] |}
                        )

                        use host = start data root [ "serve" ]
                        let errors = host.StandardError.ReadToEndAsync()
                        let output = host.StandardOutput.ReadToEndAsync()

                        try
                            waitUntil "optional failure does not prevent startup" (fun () ->
                                File.Exists(Path.Combine(data, "backend.json")) || host.HasExited)

                            Expect.isFalse
                                host.HasExited
                                (if host.HasExited then
                                     errors.GetAwaiter().GetResult()
                                 else
                                     "host remains available")

                            use client = new Client(data, root)
                            let receipt = client.Message "local-after-optional-failure" "main" "hello"
                            let session = text "session" receipt

                            client.Until(fun event -> text "kind" event = "reply" && text "session" event = session)
                            |> ignore

                            client.Close()
                            Expect.isFalse host.HasExited "shared host survives client exit"
                            stopHost host
                            Expect.equal host.ExitCode 0 (errors.GetAwaiter().GetResult())
                            output.GetAwaiter().GetResult() |> ignore
                        finally
                            if not host.HasExited then
                                stopHost host)
                testCase "host death closes MCP owners and escaped descendants"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process regression"

                    withDirectory (fun root ->
                        let data = Path.Combine(root, "data")
                        Directory.CreateDirectory data |> ignore
                        let script = Path.Combine(root, "mcp.sh")
                        File.WriteAllText(script, mcpFixtureScript)
                        let serverPid = Path.Combine(root, "server.pid")
                        let escapedPid = Path.Combine(root, "escaped.pid")

                        File.WriteAllText(
                            Path.Combine(data, "config.json"),
                            JsonSerializer.Serialize
                                {| model = {| kind = "stub" |}
                                   mcp =
                                    [ {| prefix = "owned"
                                         command = "/bin/sh"
                                         args = [ script; serverPid; "busy"; escapedPid ]
                                         discovery_timeout_ms = 5000 |} ] |}
                        )

                        use host = start data root [ "serve" ]
                        let errors = host.StandardError.ReadToEndAsync()
                        let output = host.StandardOutput.ReadToEndAsync()
                        let identities = ResizeArray<int * int64>()

                        try
                            waitUntil "shared host startup" (fun () ->
                                File.Exists(Path.Combine(data, "backend.json")) || host.HasExited)

                            Expect.isFalse host.HasExited "the host finishes the real MCP handshake"
                            let server = Int32.Parse(File.ReadAllText(serverPid).Trim())
                            let escaped = Int32.Parse(File.ReadAllText(escapedPid).Trim())
                            let stat = File.ReadAllText(sprintf "/proc/%d/stat" server)
                            let helper = Int32.Parse(stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')[1])
                            let owned = [ server; escaped; helper ]

                            for pid in owned do
                                Expect.isGreaterThan pid 1 "owned process identity is positive"
                                Expect.notEqual pid host.Id "the owner helper differs from the host"

                                Expect.notEqual
                                    pid
                                    Environment.ProcessId
                                    "the owner helper differs from the test runner"

                                use child = Process.GetProcessById pid
                                identities.Add(pid, child.StartTime.ToUniversalTime().Ticks)

                            host.Kill()
                            Expect.isTrue (host.WaitForExit 5000) "the host is killed without running its cleanup"

                            waitUntil "MCP process owner cleanup after host death" (fun () ->
                                owned |> List.forall (fun pid -> not (alive pid)))

                            Expect.isFalse (Directory.Exists(sprintf "/proc/%d" server)) "the owner reaps the server"

                            Expect.isFalse
                                (Directory.Exists(sprintf "/proc/%d" escaped))
                                "the owner reaps the escaped descendant"

                            output.GetAwaiter().GetResult() |> ignore
                            errors.GetAwaiter().GetResult() |> ignore
                        finally
                            if not host.HasExited then
                                host.Kill(true)
                                host.WaitForExit()

                            for pid, started in identities do
                                try
                                    use child = Process.GetProcessById pid

                                    if not child.HasExited && child.StartTime.ToUniversalTime().Ticks = started then
                                        child.Kill(true)
                                        child.WaitForExit(2000) |> ignore
                                with :? ArgumentException ->
                                    ())
                testCase "standalone EOF signal and host death release shell workers"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process regression"

                    for ending in [ "eof"; "signal"; "killed" ] do
                        withDirectory (fun root ->
                            let data = Path.Combine(root, "data")
                            let work = Path.Combine(root, "work")
                            Directory.CreateDirectory work |> ignore
                            let commandPid = Path.Combine(work, "command.pid")

                            let quote (value: string) =
                                "'" + value.Replace("'", "'\"'\"'") + "'"

                            let command = "printf '%s' $$ > " + quote commandPid + "; exec sleep 60"
                            use provider = new Provider(command)
                            configure data provider
                            let cli = Path.Combine(root, "sbx")

                            let listing =
                                JsonSerializer.Serialize
                                    [| {| name = "fixture"
                                          agent = "shell"
                                          status = "running"
                                          workspace = work |} |]

                            File.WriteAllText(
                                cli,
                                "#!/bin/sh\ncase \"$1\" in\nversion) echo v0.31.3 ;;\nls) printf '%s' "
                                + quote listing
                                + " ;;\npolicy) printf '{\"rules\":[]}' ;;\nexec) shift 5; exec \"$@\" ;;\n*) exit 2 ;;\nesac\n"
                            )

                            File.SetUnixFileMode(
                                cli,
                                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                            )

                            let configPath = Path.Combine(data, "config.json")

                            let config =
                                (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText configPath)
                                 |> Option.ofObj
                                 |> Option.get)
                                    .AsObject()

                            config["tools"] <-
                                System.Text.Json.Nodes.JsonNode.Parse(
                                    JsonSerializer.Serialize
                                        {| local =
                                            {| root = work
                                               excluded = ([||]: string array) |} |}
                                )

                            config["sandbox"] <-
                                System.Text.Json.Nodes.JsonNode.Parse(
                                    JsonSerializer.Serialize
                                        {| cli = cli
                                           name = "fixture"
                                           workspace = work |}
                                )

                            File.WriteAllText(configPath, config.ToJsonString())
                            use host = start data work []
                            let output = host.StandardOutput.ReadToEndAsync()
                            let errors = host.StandardError.ReadToEndAsync()
                            let identities = ResizeArray<int * int64>()

                            try
                                host.StandardInput.WriteLine(
                                    JsonSerializer.Serialize
                                        {| kind = "message"
                                           id = "launch"
                                           session = "main"
                                           workdir = work
                                           text = "run-shell" |}
                                )

                                host.StandardInput.Flush()

                                waitUntil "shell launch or host failure" (fun () ->
                                    File.Exists commandPid || host.HasExited)

                                Expect.isTrue
                                    (File.Exists commandPid)
                                    (if errors.IsCompleted then
                                         errors.Result
                                     else
                                         "shell command did not start")

                                let pid = Int32.Parse(File.ReadAllText commandPid)
                                let shellRoot = Path.Combine(data, "store", "shell-sessions")

                                let sessionDirectory =
                                    Directory.EnumerateDirectories(shellRoot, "session_*") |> Seq.exactlyOne

                                waitUntil "worker identity publication" (fun () ->
                                    let state = ShellWorkerStore.readState sessionDirectory
                                    state.workerPid > 1 && state.workerStartTicks > 0L && state.childPid = Some pid)

                                let started = ShellWorkerStore.readState sessionDirectory

                                for owned in [ pid; started.workerPid ] do
                                    Expect.isGreaterThan
                                        owned
                                        1
                                        "only positive fixture process identities can be owned"

                                    Expect.notEqual
                                        owned
                                        Environment.ProcessId
                                        "the test runner is never a cleanup target"

                                    Expect.notEqual owned host.Id "helper identities differ from the host"
                                    use candidate = Process.GetProcessById owned
                                    identities.Add(owned, candidate.StartTime.ToUniversalTime().Ticks)
                                // Let the initial result settle; closing the frontend must still stop its long command.
                                waitUntil "model observed shell handle" (fun () -> provider.RequestCount >= 2)

                                match ending with
                                | "eof" -> host.StandardInput.Close()
                                | "signal" -> kill (host.Id, 15) |> ignore
                                | _ -> host.Kill()

                                Expect.isTrue (host.WaitForExit 10000) "host exits within its cleanup wait"

                                if ending <> "killed" then
                                    Expect.equal host.ExitCode 0 (errors.GetAwaiter().GetResult())

                                waitUntil "helper and local command exit" (fun () ->
                                    not (alive pid) && not (alive started.workerPid))

                                let stopped = ShellWorkerStore.readState sessionDirectory
                                Expect.equal stopped.status "lost" "local fixture exit cannot prove Docker termination"

                                Expect.isFalse
                                    stopped.ownershipComplete
                                    "the configured remote boundary remains unknown"

                                Expect.stringContains
                                    (stopped.reason |> Option.defaultValue "")
                                    "host connection closed"
                                    "EOF records the cleanup source"

                                output.GetAwaiter().GetResult() |> ignore
                            finally
                                if not host.HasExited then
                                    host.Kill()
                                    host.WaitForExit()

                                for pid, ticks in identities do
                                    try
                                        use candidate = Process.GetProcessById pid

                                        if
                                            not candidate.HasExited
                                            && candidate.StartTime.ToUniversalTime().Ticks = ticks
                                        then
                                            candidate.Kill()
                                            candidate.WaitForExit(2000) |> ignore
                                    with :? ArgumentException ->
                                        ())
                testCase "clients share an explicit host which survives its last client"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process regression"

                    withDirectory
                    <| fun root ->
                        let data = Path.Combine(root, "data")
                        use provider = new Provider()
                        configure data provider
                        use host = start data root [ "serve" ]
                        let errors = host.StandardError.ReadToEndAsync()
                        let output = host.StandardOutput.ReadToEndAsync()
                        let path = Path.Combine(data, "backend.json")

                        try
                            waitUntil "explicit host listens" (fun () -> File.Exists path)
                            use first = new Client(data, root)
                            use second = new Client(data, root)
                            let receipt = first.Message "a" "shared" "hold-response"
                            let session = text "session" receipt
                            provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()

                            second.Send
                                {| kind = "rename"
                                   id = "rename"
                                   session_id = session
                                   title = "共同会话" |}

                            let renamed = second.Until(hasId "rename")
                            Expect.equal (text "kind" renamed) "renamed" "second client can change the same Session"

                            let observed =
                                first.Until(fun item ->
                                    text "kind" item = "session"
                                    && item.GetProperty("title").ValueKind = JsonValueKind.String
                                    && text "title" item = "共同会话")

                            Expect.equal (text "session" observed) session "other client sees the update"
                            first.Close()
                            second.Sessions "still-connected" |> ignore
                            second.Close()
                            Expect.isFalse host.HasExited "closing clients does not stop owned work"
                            provider.Release()
                            use later = new Client(data, root)
                            let database = Path.Combine(data, "store", "agent.sqlite")

                            waitUntil "accepted work finishes" (fun () ->
                                count database "SELECT COUNT(*) FROM calls WHERE state <> 'settled';" = 0L)

                            let saved =
                                later.Sessions "saved" |> List.find (fun item -> text "session" item = session)

                            Expect.equal (text "title" saved) "共同会话" "same Session persists"

                            later.Send
                                {| kind = "sessions"
                                   id = "eof-query" |}

                            later.Close()

                            Expect.isTrue
                                (later.Remaining() |> List.exists (hasId "eof-query"))
                                "attached EOF drains request responses"

                            Thread.Sleep 1300
                            Expect.isFalse host.HasExited "idle shared host requires explicit shutdown"
                            Expect.equal provider.RequestCount 1 "client changes do not duplicate model work"
                        finally
                            provider.Release()
                            stopHost host

                        Expect.equal host.ExitCode 0 (errors.GetAwaiter().GetResult())
                        Expect.isFalse (File.Exists path) "shutdown removes discovery"
                        output.GetAwaiter().GetResult() |> ignore
                testCase "open refuses an absent host and obsolete launch flags fail"
                <| fun () ->
                    withDirectory
                    <| fun root ->
                        let data = Path.Combine(root, "data")

                        for arguments in
                            [ [ "open" ]
                              [ "serve"; "--idle-exit" ]
                              [ "serve"; "--detach" ]
                              [ "serve"; "--idle-exit"; "--detach" ] ] do
                            use child = start data root arguments
                            let errors = child.StandardError.ReadToEndAsync()
                            child.StandardInput.Close()

                            try
                                Expect.isTrue (child.WaitForExit 10000) "refusal exits promptly"
                                Expect.equal child.ExitCode 2 "unsupported launch fails"

                                Expect.isNotEmpty
                                    (errors.GetAwaiter().GetResult())
                                    "failure explains the launch requirement"

                                Expect.isFalse (Directory.Exists data) "refusal does not create an owner or store"
                            finally
                                if not child.HasExited then
                                    child.Kill(true)
                                    child.WaitForExit()
                testCase "standalone script EOF includes the final reply and releases ownership"
                <| fun () ->
                    withDirectory
                    <| fun root ->
                        let data = Path.Combine(root, "data")
                        use child = start data root []
                        let errors = child.StandardError.ReadToEndAsync()
                        let output = child.StandardOutput.ReadToEndAsync()

                        try
                            child.StandardInput.WriteLine "hello foreground"
                            child.StandardInput.Close()
                            Expect.isTrue (child.WaitForExit 15000) "standalone finishes its accepted message"
                            Expect.equal child.ExitCode 0 (errors.GetAwaiter().GetResult())

                            let events =
                                output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                |> Array.map parse

                            let host = events |> Array.find (fun item -> text "kind" item = "host")

                            Expect.equal
                                (text "mode" host)
                                "standalone"
                                "the owning script receives its explicit lifetime mode"

                            Expect.isTrue
                                (events |> Array.exists (fun item -> text "kind" item = "accepted"))
                                "admission receipt"

                            Expect.isTrue
                                (events
                                 |> Array.exists (fun item ->
                                     text "kind" item = "reply"
                                     && (text "text" item |> Option.ofObj |> Option.defaultValue "")
                                         .Contains("hello foreground", StringComparison.Ordinal)))
                                "final committed reply survives EOF"

                            Expect.isFalse
                                (File.Exists(Path.Combine(data, "backend.json")))
                                "standalone never publishes a network endpoint"

                            use store =
                                Galatea.Runtime.Store.tryOpenDirectory (Path.Combine(data, "store"))
                                |> Result.defaultWith failtest
                                |> Option.get

                            Expect.equal
                                (store.Sessions() |> Result.defaultWith failtest).Length
                                1
                                "store lock released after completion"
                        finally
                            if not child.HasExited then
                                child.Kill(true)
                                child.WaitForExit()
                testCase "standalone script quit stops its host while stdin remains open"
                <| fun () ->
                    withDirectory
                    <| fun root ->
                        let data = Path.Combine(root, "data")
                        use child = start data root []
                        let errors = child.StandardError.ReadToEndAsync()
                        let output = child.StandardOutput.ReadToEndAsync()

                        try
                            child.StandardInput.WriteLine """{"kind":"quit_agent","id":"quit"}"""
                            child.StandardInput.Flush()
                            Expect.isTrue (child.WaitForExit 10000) "explicit quit does not wait for script EOF"
                            Expect.equal child.ExitCode 0 (errors.GetAwaiter().GetResult())
                            output.GetAwaiter().GetResult() |> ignore

                            use store =
                                Store.openDirectory (Path.Combine(data, "store")) |> Result.defaultWith failtest

                            Expect.isEmpty (store.Sessions() |> Result.defaultWith failtest) "quit creates no Session"
                        finally
                            if not child.HasExited then
                                child.Kill(true)
                                child.WaitForExit()
                testCase "standalone completion ignores unrelated paused Sessions"
                <| fun () ->
                    withDirectory
                    <| fun root ->
                        let data = Path.Combine(root, "data")

                        let run lines =
                            use child = start data root []
                            let errors = child.StandardError.ReadToEndAsync()
                            let output = child.StandardOutput.ReadToEndAsync()

                            try
                                child.StandardInput.Write(lines: string)
                                child.StandardInput.Close()
                                Expect.isTrue (child.WaitForExit 15000) "standalone script exits"
                                child.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult()
                            finally
                                if not child.HasExited then
                                    child.Kill(true)
                                    child.WaitForExit()

                        let creation =
                            JsonSerializer.Serialize
                                {| kind = "message"
                                   id = "old"
                                   session = "paused"
                                   workdir = root
                                   text = "notes"
                                   context_only = true |}

                        let paused, _, failure =
                            run (
                                creation
                                + "\n"
                                + """{"kind":"control","id":"pause","session":"paused","control":"pause"}"""
                                + "\n"
                            )

                        Expect.equal paused 2 "the script that pauses its own accepted work reports incomplete work"
                        Expect.stringContains failure "incomplete" "failure states the execution outcome"
                        let completed, output, error = run "new work\n"
                        Expect.equal completed 0 error

                        Expect.stringContains
                            output
                            "new work"
                            "new work completes despite the unrelated paused Session"
                testCase "standalone SIGTERM cancels an active request without waiting for its remote reply"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process regression"

                    withDirectory
                    <| fun root ->
                        let data = Path.Combine(root, "data")
                        use provider = new Provider()
                        configure data provider
                        use child = start data root []
                        let errors = child.StandardError.ReadToEndAsync()
                        let output = child.StandardOutput.ReadToEndAsync()

                        try
                            child.StandardInput.WriteLine "hold-response"
                            child.StandardInput.Flush()
                            provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()
                            Expect.isFalse (File.Exists(Path.Combine(data, "backend.json"))) "no hidden shared host"
                            stopHost child
                            Expect.equal child.ExitCode 0 (errors.GetAwaiter().GetResult())

                            use store =
                                Galatea.Runtime.Store.tryOpenDirectory (Path.Combine(data, "store"))
                                |> Result.defaultWith failtest
                                |> Option.get

                            Expect.equal
                                (store.Sessions() |> Result.defaultWith failtest).Length
                                1
                                "shutdown saves history and releases ownership"
                        finally
                            provider.Release()

                            if not child.HasExited then
                                child.Kill(true)
                                child.WaitForExit()

                            output.GetAwaiter().GetResult() |> ignore ] ]
