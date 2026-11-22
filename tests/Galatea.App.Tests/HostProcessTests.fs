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
open Galatea.Agent
open Galatea.App.Providers
open Galatea.App.Transport
open Expecto
open Microsoft.Data.Sqlite

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

let private waitUntil label predicate =
    task {
        let timer = Stopwatch.StartNew()

        while not (predicate ()) do
            Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 15.) ("timeout: " + label)
            do! System.Threading.Tasks.Task.Delay(20)

        return ()
    }

let private parse (text: string) =
    use document = JsonDocument.Parse text
    document.RootElement.Clone()

let private text name (value: JsonElement) =
    value.GetProperty(name: string).GetString()

let private hasId id (value: JsonElement) =
    Galatea.Tui.ClientJson.notificationId value = Some id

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
    let child = start data work [ "attach" ]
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
        task {
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
            let mutable found = None

            while found.IsNone do
                let! event = events.Reader.ReadAsync(timeout.Token).AsTask()

                if predicate event then
                    found <- Some event

            return found.Value
        }

    member this.MessageIn id selector message directory =
        task {
            this.Send
                {| kind = "message"
                   id = id
                   session = selector
                   workdir = directory
                   text = message |}

            let! receipt = this.Until(hasId id)
            Expect.equal (text "kind" receipt) "accepted" (receipt.GetRawText())
            return receipt
        }

    member this.Message id selector message =
        task { return! this.MessageIn id selector message work }

    member this.Sessions id =
        task {
            this.Send {| kind = "sessions"; id = id |}
            let! awaited4 = this.Until(hasId id)

            return
                (awaited4).GetProperty("items").GetProperty("entries").EnumerateArray()
                |> Seq.map (fun entry -> entry.GetProperty "snapshot")
                |> Seq.toList
        }

    member _.Close() =
        task {
            if not closed then
                closed <- true
                let awaited5 = child.StandardInput.Close()
                awaited5
                let! awaited2 = Galatea.TestSupport.TestWait.ForExit(child, 10000)
                Expect.isTrue (awaited2) "open exits after receipts"
                let! awaited6 = errors
                Expect.equal child.ExitCode 0 (awaited6)
                return! pump.WaitAsync(TimeSpan.FromSeconds 2.)
        }

    member _.Remaining() =
        let remaining = ResizeArray<JsonElement>()
        let mutable event = Unchecked.defaultof<JsonElement>

        while events.Reader.TryRead(&event) do
            remaining.Add event

        Seq.toList remaining

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    if not child.HasExited then
                        child.Kill(true)
                        do! Galatea.TestSupport.TestWait.Exit(child)

                    let awaited8 = child.Dispose()
                    return awaited8
                }
                :> Task
            )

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
                              arguments = JsonSerializer.Serialize {| command = shellCommand.Value |} |} |]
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
                let awaited9 = context.Response.Close()
                awaited9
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

                    if context.Request.IsWebSocketRequest then
                        context.Response.StatusCode <- 426
                        context.Response.Close()
                    else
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

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    release.TrySetResult() |> ignore
                    stop.Cancel()
                    do! serving
                    let awaited11 = listener.Close()
                    awaited11

                    try
                        do! Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds 5.)
                    with :? OperationCanceledException when stop.IsCancellationRequested ->
                        ()

                    let awaited13 = stop.Dispose()
                    return awaited13
                }
                :> Task
            )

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
                   max_tokens = 1024
                   base_url = $"http://127.0.0.1:%d{provider.Port}/v1" |} |}
    )

let private withDirectory action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-host-" + Guid.NewGuid().ToString("N"))

        if OperatingSystem.IsWindows() then
            Directory.CreateDirectory root |> ignore
        else
            Directory.CreateDirectory(
                root,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )
            |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let private command data work arguments =
    task {
        use child = start data work arguments
        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()
        let awaited14 = child.StandardInput.Close()
        awaited14

        return!
            (Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        let! awaited4 = Galatea.TestSupport.TestWait.ForExit(child, 10000)
                        Expect.isTrue (awaited4) "command exits promptly"
                        let! awaited15 = output
                        let! awaited16 = errors
                        return child.ExitCode, awaited15, awaited16
                    })
                (fun () ->
                    task {
                        if not child.HasExited then
                            child.Kill(true)
                            return! Galatea.TestSupport.TestWait.Exit(child)
                    }))
    }

let private stopHost (child: Process) =
    task {
        if not child.HasExited then
            kill (child.Id, 15) |> ignore
            let! awaited6 = Galatea.TestSupport.TestWait.ForExit(child, 10000)

            if not (awaited6) then
                child.Kill(true)
                do! Galatea.TestSupport.TestWait.Exit(child)
                return failtest "foreground shutdown did not complete"
    }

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

/// The new core store of an application data directory, opened beside any running host.
let private agentStore (data: string) =
    Galatea.Agent.Store.Open(Path.Combine(data, "agent"))

/// Whether a Session's active path ends with an assistant turn.
let private answered (store: Galatea.Agent.Store) (session: Galatea.Agent.Session) =
    store.Path session.id
    |> List.tryLast
    |> Option.exists (fun message ->
        match message.body with
        | Galatea.Agent.MessageBody.Assistant _ -> true
        | _ -> false)

/// The store holds `expected` Sessions and no host still owns their roots.
let private expectReleased (data: string) expected message =
    use store = agentStore data
    let sessions = store.Sessions()
    Expect.equal sessions.Length expected message

    for root in sessions |> List.map _.root |> List.distinct do
        match Galatea.Agent.Ownership.TryClaim(store, root) with
        | Some owned -> (owned :> IDisposable).Dispose()
        | None -> failtestf "%s: a host still owns a root Session." message

let tests =
    testList
        "host processes"
        [ testList
              "integration"
              [ testCaseTask "CLI guidance help does not initialize application data"
                <| fun () ->
                    task {
                        do!
                            withDirectory (fun root ->
                                task {
                                    let data = Path.Combine(root, "not-created")

                                    for arguments in
                                        [ [ "--help" ]; [ "-h" ]; [ "help" ]; [ "auth" ]; [ "auth"; "--help" ] ] do
                                        let! code, output, errors = command data root arguments
                                        Expect.equal code 0 errors

                                        Expect.stringContains
                                            output
                                            "GALATEA_HOME"
                                            "help explains the configuration boundary"

                                        Expect.stringContains
                                            output
                                            "consent"
                                            "authentication actions are discoverable"

                                        Expect.isFalse (Directory.Exists data) "help creates no configuration or store"

                                    return ()
                                })

                    }

                testCaseTask "CLI guidance identifies configuration failures before starting a host"
                <| fun () ->
                    task {
                        do!
                            withDirectory (fun root ->
                                task {
                                    let config = Path.Combine(root, "config.json")
                                    let invalid = "{invalid configuration"
                                    File.WriteAllText(config, invalid)

                                    for arguments in [ [ "host" ]; [ "auth"; "status" ] ] do
                                        let! code, output, errors = command root root arguments
                                        Expect.equal code 2 "invalid configuration refuses startup"
                                        Expect.isEmpty output "errors do not enter machine-readable output"

                                        Expect.stringContains
                                            errors
                                            config
                                            "error identifies the selected configuration"

                                        Expect.stringContains errors "Fix this file" "error explains recovery"

                                        Expect.isFalse (Fixtures.hasSharedHost root) "no ready host is published"

                                    return
                                        Expect.equal
                                            (File.ReadAllText config)
                                            invalid
                                            "diagnostics do not replace broken configuration"
                                })

                    }

                testCaseTask "the launching client reports errors before background detachment"
                <| fun () ->
                    withDirectory (fun root ->
                        task {
                            let claim = BackendDiscovery.claimSupervisor root |> Result.defaultWith failtest
                            claim.Dispose()
                            let log = BackendDiscovery.supervisorLog root
                            Directory.CreateDirectory log |> ignore

                            let! code, output, errors = command root root [ "list" ]
                            Expect.equal code 2 "failure to open the supervisor log prevents startup"
                            Expect.isEmpty output "startup diagnostics go to stderr"
                            Expect.stringContains errors log "the launch reports the child's startup failure"
                        })

                testCaseTask "a detached Linux host redirects its native standard descriptors"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            do!
                                withDirectory (fun root ->
                                    task {
                                        use child = start root root [ "host"; "--background" ]
                                        child.StandardInput.Close()

                                        return!
                                            Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            waitUntil "background host ready" (fun () ->
                                                                Fixtures.hasSharedHost root)

                                                        let descriptor fd =
                                                            FileInfo($"/proc/%d{child.Id}/fd/%d{fd}").LinkTarget

                                                        let log = BackendDiscovery.supervisorLog root

                                                        Expect.equal
                                                            (descriptor 0)
                                                            "/dev/null"
                                                            "native stdin reaches EOF"

                                                        Expect.equal
                                                            (descriptor 1)
                                                            log
                                                            "native stdout survives the launcher"

                                                        Expect.equal
                                                            (descriptor 2)
                                                            log
                                                            "native stderr survives the launcher"
                                                    })
                                                (fun () -> stopHost child)
                                    })
                    }

                testCaseTask "CLI guidance preserves explicit registration selection and does not expose tokens"
                <| fun () ->
                    task {
                        do!
                            withDirectory (fun root ->
                                task {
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

                                        let! code, output, errors = command root root [ "auth"; "status"; selected ]
                                        Expect.equal code 0 errors
                                        Expect.stringContains output state "status distinguishes the credential state"

                                        Expect.stringContains
                                            output
                                            ("galatea auth " + nextAction)
                                            "status provides the correct next action"

                                        Expect.stringContains
                                            output
                                            selected
                                            "follow-up keeps the selected registration"

                                        Expect.stringContains
                                            errors
                                            selected
                                            "command identifies the selected registration"

                                        Expect.isFalse
                                            ((output + errors).Contains "fixture-secret")
                                            "credentials stay out of diagnostics"

                                    return
                                        Expect.sequenceEqual
                                            (File.ReadAllBytes defaultPath)
                                            original
                                            "another registration is untouched"
                                })

                    }

                testCaseTask "CLI status waits for credential transactions before diagnosing interrupted refreshes"
                <| fun () ->
                    task {
                        for completed in [ true; false ] do
                            do!
                                withDirectory (fun root ->
                                    task {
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
                                        let! awaited20 = ChatGptCredentials.acquire path CancellationToken.None
                                        use held = awaited20
                                        ChatGptCredentials.writeText marker "Refresh in progress."
                                        use child = start root root [ "auth"; "status"; path ]
                                        let output = child.StandardOutput.ReadToEndAsync()
                                        let awaited21 = child.StandardInput.Close()
                                        awaited21

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! announced =
                                                            child.StandardError
                                                                .ReadLineAsync()
                                                                .WaitAsync(TimeSpan.FromSeconds 5.)


                                                        Expect.stringContains
                                                            (nonNull announced)
                                                            path
                                                            "the status command has started"

                                                        let errors = child.StandardError.ReadToEndAsync()

                                                        let! awaited8 =
                                                            Galatea.TestSupport.TestWait.ForExit(child, 500)

                                                        Expect.isFalse
                                                            (awaited8)
                                                            "status waits for the credential lock"

                                                        if completed then
                                                            ChatGptCredentials.write
                                                                path
                                                                { registration with
                                                                    email = Some "refreshed@example.test"
                                                                    tokens =
                                                                        Some
                                                                            { tokens with
                                                                                expiresAt =
                                                                                    DateTimeOffset.UtcNow.AddHours 1. } }

                                                            File.Delete marker

                                                        let saved = File.ReadAllBytes path
                                                        let awaited23 = held.Dispose()
                                                        awaited23

                                                        let! awaited9 =
                                                            Galatea.TestSupport.TestWait.ForExit(child, 10000)

                                                        Expect.isTrue
                                                            (awaited9)
                                                            "status completes after the transaction releases its lock"

                                                        let! awaited24 = errors
                                                        Expect.equal child.ExitCode 0 (awaited24)
                                                        let! text = output

                                                        if completed then
                                                            Expect.stringContains
                                                                text
                                                                "refreshed@example.test"
                                                                "status reads the committed registration"

                                                            Expect.isFalse
                                                                (text.Contains "interrupted")
                                                                "a completed refresh needs no recovery"

                                                            Expect.isFalse
                                                                (text.Contains "expired")
                                                                "status reads the committed token expiry"
                                                        else
                                                            Expect.stringContains
                                                                text
                                                                "refresh was interrupted"
                                                                "an abandoned journal requires recovery"

                                                            Expect.stringContains
                                                                text
                                                                "galatea auth login"
                                                                "status explains recovery"

                                                        Expect.sequenceEqual
                                                            (File.ReadAllBytes path)
                                                            saved
                                                            "status does not change credentials"

                                                        return
                                                            Expect.equal
                                                                (File.Exists marker)
                                                                (not completed)
                                                                "status does not clear recovery evidence"
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not child.HasExited then
                                                            child.Kill(true)
                                                            return! Galatea.TestSupport.TestWait.Exit(child)
                                                    }))
                                    })

                    }

                testCaseTask "CLI guidance formats authentication failures without exception internals"
                <| fun () ->
                    task {
                        do!
                            withDirectory (fun root ->
                                task {
                                    let missing = Path.Combine(root, "missing-account.json")
                                    let! code, output, errors = command root root [ "auth"; "models"; missing ]
                                    Expect.equal code 2 "missing credentials fail without a provider request"
                                    Expect.isEmpty output "failed discovery emits no model rows"
                                    Expect.stringContains errors missing "failure identifies the registration"
                                    Expect.stringContains errors "galatea auth login" "failure explains recovery"

                                    Expect.isFalse
                                        (errors.Contains "kind =")
                                        "structured errors are rendered for users"

                                    return
                                        Expect.isFalse
                                            (errors.Contains "NotStarted")
                                            "execution evidence is not a CLI instruction"
                                })

                    }

                testCaseTask "MCP setup failure and cancellation close all started mount processes"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process regression"

                        for mode in [ "bad"; "wait" ] do
                            do!
                                withDirectory (fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")
                                        Directory.CreateDirectory data |> ignore
                                        let fixture = Path.Combine(root, "mcp.sh")
                                        File.WriteAllText(fixture, mcpFixtureScript)

                                        let owners =
                                            [ Path.Combine(root, "first.pid"); Path.Combine(root, "second.pid") ]

                                        let mounts =
                                            List.zip [ "first", "good"; "second", mode ] owners
                                            |> List.map (fun ((prefix, mode), pid) ->
                                                {| prefix = prefix
                                                   required = true
                                                   command = "/bin/sh"
                                                   args = [ fixture; pid; mode; pid + ".escaped" ] |})

                                        File.WriteAllText(
                                            Path.Combine(data, "config.json"),
                                            JsonSerializer.Serialize
                                                {| model = {| kind = "stub" |}
                                                   mcp = mounts |}
                                        )

                                        use host = start data root [ "host" ]
                                        let errors = host.StandardError.ReadToEndAsync()
                                        let output = host.StandardOutput.ReadToEndAsync()
                                        let identities = ResizeArray<int * int64>()

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        for owner in
                                                            (owners
                                                             |> List.collect (fun path -> [ path; path + ".escaped" ])) do
                                                            do!
                                                                waitUntil "MCP process startup" (fun () ->
                                                                    (File.Exists owner
                                                                     && File.ReadAllText(owner).Trim().Length > 0)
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

                                                            Expect.isGreaterThan
                                                                pid
                                                                1
                                                                "fixture process identity is positive"

                                                            Expect.notEqual
                                                                pid
                                                                host.Id
                                                                "the fixture cannot name its host"

                                                            Expect.notEqual
                                                                pid
                                                                Environment.ProcessId
                                                                "the fixture cannot name the test runner"

                                                            if alive pid then
                                                                try
                                                                    use child = Process.GetProcessById pid

                                                                    identities.Add(
                                                                        pid,
                                                                        child.StartTime.ToUniversalTime().Ticks
                                                                    )
                                                                with :? ArgumentException ->
                                                                    ()

                                                        if mode = "wait" then
                                                            do! stopHost host
                                                        else
                                                            let! awaited13 =
                                                                Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                                            Expect.isTrue (awaited13) "failed startup exits"

                                                        let! error = errors

                                                        Expect.equal
                                                            host.ExitCode
                                                            (if mode = "wait" then 0 else 2)
                                                            error

                                                        if mode = "bad" then
                                                            Expect.stringContains
                                                                error
                                                                "protocol version"
                                                                "the setup failure survives cleanup"

                                                        for owner in
                                                            (owners
                                                             |> List.collect (fun path -> [ path; path + ".escaped" ])) do
                                                            let pid = Int32.Parse(File.ReadAllText(owner).Trim())

                                                            Expect.isFalse
                                                                (alive pid)
                                                                "every started mount process exits"

                                                        Expect.isFalse
                                                            (Fixtures.hasSharedHost data)
                                                            "failed or cancelled setup never publishes a host"

                                                        let! _ = output
                                                        return ()
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not host.HasExited then
                                                            host.Kill(true)
                                                            do! Galatea.TestSupport.TestWait.Exit(host)

                                                        for pid, started in identities do
                                                            try
                                                                use child = Process.GetProcessById pid

                                                                if
                                                                    not child.HasExited
                                                                    && child.StartTime.ToUniversalTime().Ticks = started
                                                                then
                                                                    child.Kill(true)

                                                                    let! awaited15 =
                                                                        Galatea.TestSupport.TestWait.ForExit(
                                                                            child,
                                                                            2000
                                                                        )

                                                                    awaited15 |> ignore
                                                            with :? ArgumentException ->
                                                                ()

                                                        return ()
                                                    }))
                                    })

                    }
                testCaseTask "optional MCP setup failure leaves local Sessions available"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process regression"

                        do!
                            withDirectory (fun root ->
                                task {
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
                                                     args = [ fixture; owner; "bad"; owner + ".escaped" ] |} ] |}
                                    )

                                    use host = start data root [ "host" ]
                                    let errors = host.StandardError.ReadToEndAsync()
                                    let output = host.StandardOutput.ReadToEndAsync()

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        waitUntil
                                                            "optional failure does not prevent startup"
                                                            (fun () -> Fixtures.hasSharedHost data || host.HasExited)


                                                    let! awaited30 =
                                                        task {
                                                            if host.HasExited then
                                                                return! errors
                                                            else
                                                                return "host remains available"
                                                        }

                                                    Expect.isFalse host.HasExited (awaited30)
                                                    use client = new Client(data, root)

                                                    let! receipt =
                                                        client.Message "local-after-optional-failure" "main" "hello"

                                                    let session = text "session" receipt

                                                    let! awaited32 =
                                                        client.Until(fun event ->
                                                            Galatea.Tui.ClientJson.assistantReply event
                                                            |> Option.exists (fun (owner, _) ->
                                                                Some owner = Option.ofObj session))

                                                    awaited32 |> ignore
                                                    do! client.Close()
                                                    Expect.isFalse host.HasExited "shared host survives client exit"
                                                    do! stopHost host
                                                    let! awaited34 = errors
                                                    Expect.equal host.ExitCode 0 (awaited34)
                                                    let! _ = output
                                                    return ()
                                                })
                                            (fun () ->
                                                task {
                                                    if not host.HasExited then
                                                        return! stopHost host
                                                }))
                                })

                    }
                testCaseTask "host death closes MCP owners and escaped descendants"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process regression"

                        do!
                            withDirectory (fun root ->
                                task {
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
                                                     args = [ script; serverPid; "busy"; escapedPid ] |} ] |}
                                    )

                                    use host = start data root [ "host" ]
                                    let errors = host.StandardError.ReadToEndAsync()
                                    let output = host.StandardOutput.ReadToEndAsync()
                                    let identities = ResizeArray<int * int64>()

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        waitUntil "shared host startup" (fun () ->
                                                            Fixtures.hasSharedHost data || host.HasExited)


                                                    Expect.isFalse
                                                        host.HasExited
                                                        "the host finishes the real MCP handshake"

                                                    let server = Int32.Parse(File.ReadAllText(serverPid).Trim())
                                                    let escaped = Int32.Parse(File.ReadAllText(escapedPid).Trim())
                                                    let stat = File.ReadAllText(sprintf "/proc/%d/stat" server)

                                                    let helper =
                                                        Int32.Parse(
                                                            stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')[1]
                                                        )

                                                    let owned = [ server; escaped; helper ]

                                                    for pid in owned do
                                                        Expect.isGreaterThan
                                                            pid
                                                            1
                                                            "owned process identity is positive"

                                                        Expect.notEqual
                                                            pid
                                                            host.Id
                                                            "the owner helper differs from the host"

                                                        Expect.notEqual
                                                            pid
                                                            Environment.ProcessId
                                                            "the owner helper differs from the test runner"

                                                        use child = Process.GetProcessById pid
                                                        identities.Add(pid, child.StartTime.ToUniversalTime().Ticks)

                                                    host.Kill()
                                                    let! awaited20 = Galatea.TestSupport.TestWait.ForExit(host, 5000)

                                                    Expect.isTrue
                                                        (awaited20)
                                                        "the host is killed without running its cleanup"

                                                    do!
                                                        waitUntil
                                                            "MCP process owner cleanup after host death"
                                                            (fun () ->
                                                                owned |> List.forall (fun pid -> not (alive pid)))


                                                    Expect.isFalse
                                                        (Directory.Exists(sprintf "/proc/%d" server))
                                                        "the owner reaps the server"

                                                    Expect.isFalse
                                                        (Directory.Exists(sprintf "/proc/%d" escaped))
                                                        "the owner reaps the escaped descendant"

                                                    let! awaited36 = output
                                                    awaited36 |> ignore
                                                    let! _ = errors
                                                    return ()
                                                })
                                            (fun () ->
                                                task {
                                                    if not host.HasExited then
                                                        host.Kill(true)
                                                        do! Galatea.TestSupport.TestWait.Exit(host)

                                                    for pid, started in identities do
                                                        try
                                                            use child = Process.GetProcessById pid

                                                            if
                                                                not child.HasExited
                                                                && child.StartTime.ToUniversalTime().Ticks = started
                                                            then
                                                                child.Kill(true)

                                                                let! awaited23 =
                                                                    Galatea.TestSupport.TestWait.ForExit(child, 2000)

                                                                awaited23 |> ignore
                                                        with :? ArgumentException ->
                                                            ()

                                                    return ()
                                                }))
                                })

                    }
                testCaseTask "standalone EOF signal and host death stop shell commands"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process regression"

                        for ending in [ "eof"; "signal"; "killed" ] do
                            do!
                                withDirectory (fun root ->
                                    task {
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
                                            UnixFileMode.UserRead
                                            ||| UnixFileMode.UserWrite
                                            ||| UnixFileMode.UserExecute
                                        )

                                        let configPath = Path.Combine(data, "config.json")

                                        let config =
                                            (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText configPath)
                                             |> Option.ofObj
                                             |> Option.get)
                                                .AsObject()

                                        config["tools"] <-
                                            System.Text.Json.Nodes.JsonNode.Parse(
                                                JsonSerializer.Serialize {| local = {| root = work |} |}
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

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        host.StandardInput.WriteLine(
                                                            JsonSerializer.Serialize
                                                                {| kind = "message"
                                                                   id = "launch"
                                                                   session = "main"
                                                                   workdir = work
                                                                   text = "run-shell" |}
                                                        )

                                                        host.StandardInput.Flush()

                                                        do!
                                                            waitUntil "shell launch or host failure" (fun () ->
                                                                File.Exists commandPid || host.HasExited)


                                                        Expect.isTrue
                                                            (File.Exists commandPid)
                                                            (if errors.IsCompleted then
                                                                 errors.Result
                                                             else
                                                                 "shell command did not start")

                                                        let pid = Int32.Parse(File.ReadAllText commandPid)

                                                        for owned in [ pid ] do
                                                            Expect.isGreaterThan
                                                                owned
                                                                1
                                                                "only positive fixture process identities can be owned"

                                                            Expect.notEqual
                                                                owned
                                                                Environment.ProcessId
                                                                "the test runner is never a cleanup target"

                                                            Expect.notEqual
                                                                owned
                                                                host.Id
                                                                "command identity differs from the host"

                                                            use candidate = Process.GetProcessById owned

                                                            identities.Add(
                                                                owned,
                                                                candidate.StartTime.ToUniversalTime().Ticks
                                                            )

                                                        do!
                                                            waitUntil "model observed shell handle" (fun () ->
                                                                provider.RequestCount >= 2)


                                                        match ending with
                                                        | "eof" ->
                                                            let awaited38 = host.StandardInput.Close()
                                                            awaited38
                                                        | "signal" -> kill (host.Id, 15) |> ignore
                                                        | _ -> host.Kill()

                                                        let! awaited26 =
                                                            Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                                        Expect.isTrue (awaited26) "host exits within its cleanup wait"

                                                        if ending <> "killed" then
                                                            let! awaited39 = errors
                                                            Expect.equal host.ExitCode 0 (awaited39)

                                                        do!
                                                            waitUntil "local command exits" (fun () ->
                                                                not (alive pid))

                                                        let! _ = output
                                                        return ()
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not host.HasExited then
                                                            host.Kill()
                                                            do! Galatea.TestSupport.TestWait.Exit(host)

                                                        for pid, ticks in identities do
                                                            try
                                                                use candidate = Process.GetProcessById pid

                                                                if
                                                                    not candidate.HasExited
                                                                    && candidate.StartTime.ToUniversalTime().Ticks = ticks
                                                                then
                                                                    candidate.Kill()

                                                                    let! awaited29 =
                                                                        Galatea.TestSupport.TestWait.ForExit(
                                                                            candidate,
                                                                            2000
                                                                        )

                                                                    awaited29 |> ignore
                                                            with :? ArgumentException ->
                                                                ()

                                                        return ()
                                                    }))
                                    })

                    }
                testCaseTask "clients share an explicit host which survives its last client"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process regression"

                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")
                                    use provider = new Provider()
                                    configure data provider
                                    use host = start data root [ "host" ]
                                    let errors = host.StandardError.ReadToEndAsync()
                                    let output = host.StandardOutput.ReadToEndAsync()
                                    let path = data

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        waitUntil "explicit host listens" (fun () ->
                                                            Fixtures.hasSharedHost path)

                                                    use first = new Client(data, root)
                                                    use second = new Client(data, root)
                                                    let! receipt = first.Message "a" "shared" "hold-response"
                                                    let session = text "session" receipt

                                                    do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)


                                                    second.Send
                                                        {| kind = "rename"
                                                           id = "rename"
                                                           session_id = session
                                                           title = "共同会话" |}

                                                    let! renamed = second.Until(hasId "rename")

                                                    Expect.equal
                                                        (text "kind" renamed)
                                                        "renamed"
                                                        "second client can change the same Session"

                                                    let! observed =
                                                        first.Until(fun item ->
                                                            text "kind" item = "session"
                                                            && (match
                                                                    item.GetProperty("snapshot").TryGetProperty
                                                                        "title"
                                                                with
                                                                | true, title -> title.GetString() = "共同会话"
                                                                | false, _ -> false))


                                                    Expect.equal
                                                        (text "session" (observed.GetProperty "snapshot"))
                                                        session
                                                        "other client sees the update"

                                                    do! first.Close()
                                                    let! awaited46 = second.Sessions "still-connected"
                                                    awaited46 |> ignore
                                                    do! second.Close()

                                                    Expect.isFalse
                                                        host.HasExited
                                                        "closing clients does not stop owned work"

                                                    provider.Release()
                                                    use later = new Client(data, root)

                                                    do!
                                                        waitUntil "accepted work finishes" (fun () ->
                                                            use store = agentStore data
                                                            store.Sessions() |> List.exists (answered store))

                                                    let! awaited48 = later.Sessions "saved"

                                                    let saved =
                                                        awaited48
                                                        |> List.find (fun item -> text "session" item = session)

                                                    Expect.equal (text "title" saved) "共同会话" "same Session persists"

                                                    later.Send
                                                        {| kind = "sessions"
                                                           id = "eof-query" |}

                                                    do! later.Close()

                                                    Expect.isTrue
                                                        (later.Remaining() |> List.exists (hasId "eof-query"))
                                                        "attached EOF drains request responses"

                                                    do! System.Threading.Tasks.Task.Delay(1300)

                                                    Expect.isFalse
                                                        host.HasExited
                                                        "idle shared host requires explicit shutdown"

                                                    return
                                                        Expect.equal
                                                            provider.RequestCount
                                                            1
                                                            "client changes do not duplicate model work"
                                                })
                                            (fun () ->
                                                task {
                                                    provider.Release()
                                                    return! stopHost host
                                                }))

                                    let! awaited50 = errors
                                    Expect.equal host.ExitCode 0 (awaited50)
                                    Expect.isFalse (Fixtures.hasSharedHost path) "shutdown removes discovery"
                                    let! _ = output
                                    return ()
                                }
                    }
                testCaseTask "list starts the background host, which outlives the command until stop"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")

                                    try
                                        let! code, output, errors = command data root [ "list" ]
                                        Expect.equal code 0 errors
                                        Expect.equal output "" "a new application directory has no Sessions"
                                        Expect.isTrue (Fixtures.hasSharedHost data) "the background host keeps running"

                                        let! code, output, errors = command data root [ "list" ]
                                        Expect.equal code 0 errors
                                        Expect.equal output "" "a second command attaches to the same host"

                                        let! code, _, errors = command data root [ "stop" ]
                                        Expect.equal code 0 errors

                                        do!
                                            waitUntil "background host stops" (fun () ->
                                                not (Fixtures.hasSharedHost data))
                                    finally
                                        if Fixtures.hasSharedHost data then
                                            command data root [ "stop" ] |> fun work -> work.Wait()
                                }
                    }
                testCaseTask "CLI list and stop drain snapshots across multiple Session pages"
                <| fun () ->
                    withDirectory (fun root ->
                        task {
                            let data = Path.Combine(root, "data")
                            let selectors = [ for index in 1..40 -> sprintf "session-%02d" index ]

                            try
                                let! code, _, errors = command data root [ "list" ]
                                Expect.equal code 0 errors

                                do
                                    use store = Store.Open(Config.storeDirectory data)

                                    let settings =
                                        { model = "echo"
                                          effort = None
                                          directory = root
                                          tools = Set.empty
                                          mode = PermissionMode.Default }

                                    for selector in selectors do
                                        store.CreateSession(
                                            settings,
                                            None,
                                            None,
                                            DateTimeOffset.UtcNow,
                                            SessionId selector
                                        )
                                        |> Result.defaultWith failtest
                                        |> ignore

                                let! code, output, errors = command data root [ "list" ]
                                Expect.equal code 0 errors

                                let listed =
                                    output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                    |> Array.map (fun line -> line.Split('\t')[0])

                                Expect.equal (Set.ofArray listed) (Set.ofList selectors) "all pages complete"
                                Expect.hasLength listed selectors.Length "each Session appears once"

                                let! code, output, errors = command data root [ "stop"; selectors.Head ]
                                Expect.equal code 0 errors
                                Expect.stringContains output selectors.Head "the targeted stop receives its receipt"

                                let! code, _, errors = command data root [ "stop" ]
                                Expect.equal code 0 errors
                                do! waitUntil "background host stops" (fun () -> not (Fixtures.hasSharedHost data))
                            finally
                                if Fixtures.hasSharedHost data then
                                    command data root [ "stop" ] |> fun work -> work.Wait()
                        })

                testCaseTask "concurrent launches share one background host"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")

                                    try
                                        let! results =
                                            System.Threading.Tasks.Task.WhenAll(
                                                [| command data root [ "list" ]; command data root [ "list" ] |]
                                            )

                                        for code, _, errors in results do
                                            Expect.equal code 0 ("both launches attach: " + errors)

                                        Expect.equal
                                            (match BackendDiscovery.list data with
                                             | Ok hosts -> hosts.Length
                                             | Error _ -> -1)
                                            1
                                            "one host serves the application directory"
                                    finally
                                        if Fixtures.hasSharedHost data then
                                            command data root [ "stop" ] |> fun work -> work.Wait()
                                }
                    }
                testCaseTask "stop refuses an absent host"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")

                                    for arguments in [ [ "stop" ] ] do
                                        use child = start data root arguments
                                        let errors = child.StandardError.ReadToEndAsync()
                                        let awaited52 = child.StandardInput.Close()
                                        awaited52

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! awaited34 =
                                                            Galatea.TestSupport.TestWait.ForExit(child, 10000)

                                                        Expect.isTrue (awaited34) "refusal exits promptly"
                                                        Expect.equal child.ExitCode 2 "unsupported launch fails"
                                                        let! awaited53 = errors

                                                        Expect.isNotEmpty
                                                            (awaited53)
                                                            "failure explains the launch requirement"

                                                        return
                                                            Expect.isFalse
                                                                (Directory.Exists data)
                                                                "refusal does not create an owner or store"
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not child.HasExited then
                                                            child.Kill(true)
                                                            return! Galatea.TestSupport.TestWait.Exit(child)
                                                    }))

                                    return ()
                                }
                    }
                testCaseTask "standalone script EOF includes the final reply and releases ownership"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")
                                    use child = start data root []
                                    let errors = child.StandardError.ReadToEndAsync()
                                    let output = child.StandardOutput.ReadToEndAsync()

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    child.StandardInput.WriteLine "hello foreground"
                                                    let awaited54 = child.StandardInput.Close()
                                                    awaited54
                                                    let! awaited36 = Galatea.TestSupport.TestWait.ForExit(child, 15000)

                                                    Expect.isTrue
                                                        (awaited36)
                                                        "standalone finishes its accepted message"

                                                    let! awaited55 = errors
                                                    Expect.equal child.ExitCode 0 (awaited55)
                                                    let! awaited56 = output

                                                    let events =
                                                        awaited56.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                                        |> Array.map parse

                                                    let host =
                                                        events |> Array.find (fun item -> text "kind" item = "host")

                                                    Expect.equal
                                                        (text "kind" (host.GetProperty("host").GetProperty "mode"))
                                                        "standalone"
                                                        "the owning script receives its explicit lifetime mode"

                                                    Expect.isTrue
                                                        (events
                                                         |> Array.exists (fun item -> text "kind" item = "accepted"))
                                                        "admission receipt"

                                                    Expect.isTrue
                                                        (events
                                                         |> Array.exists (fun item ->
                                                             Galatea.Tui.ClientJson.assistantReply item
                                                             |> Option.exists (fun (_, reply) ->
                                                                 reply.Contains(
                                                                     "hello foreground",
                                                                     StringComparison.Ordinal
                                                                 ))))
                                                        "final committed reply survives EOF"

                                                    Expect.isFalse
                                                        (Fixtures.hasSharedHost data)
                                                        "standalone never publishes a network endpoint"

                                                    return expectReleased data 1 "store lock released after completion"
                                                })
                                            (fun () ->
                                                task {
                                                    if not child.HasExited then
                                                        child.Kill(true)
                                                        return! Galatea.TestSupport.TestWait.Exit(child)
                                                }))
                                }
                    }
                testCaseTask "standalone script quit stops its host while stdin remains open"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")
                                    use child = start data root []
                                    let errors = child.StandardError.ReadToEndAsync()
                                    let output = child.StandardOutput.ReadToEndAsync()

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    child.StandardInput.WriteLine
                                                        """{"kind":"quit_agent","id":"quit"}"""

                                                    child.StandardInput.Flush()
                                                    let! awaited38 = Galatea.TestSupport.TestWait.ForExit(child, 10000)

                                                    Expect.isTrue
                                                        (awaited38)
                                                        "explicit quit does not wait for script EOF"

                                                    let! awaited58 = errors
                                                    Expect.equal child.ExitCode 0 (awaited58)
                                                    let! awaited59 = output
                                                    awaited59 |> ignore

                                                    use store = agentStore data

                                                    return Expect.isEmpty (store.Sessions()) "quit creates no Session"
                                                })
                                            (fun () ->
                                                task {
                                                    if not child.HasExited then
                                                        child.Kill(true)
                                                        return! Galatea.TestSupport.TestWait.Exit(child)
                                                }))
                                }
                    }
                testCaseTask "standalone completion ignores unrelated Sessions"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")

                                    let run lines =
                                        task {
                                            use child = start data root []
                                            let errors = child.StandardError.ReadToEndAsync()
                                            let output = child.StandardOutput.ReadToEndAsync()

                                            return!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            child.StandardInput.Write(lines: string)
                                                            let awaited61 = child.StandardInput.Close()
                                                            awaited61

                                                            let! awaited40 =
                                                                Galatea.TestSupport.TestWait.ForExit(child, 15000)

                                                            Expect.isTrue (awaited40) "standalone script exits"
                                                            let! awaited62 = output
                                                            let! awaited63 = errors
                                                            return child.ExitCode, awaited62, awaited63
                                                        })
                                                    (fun () ->
                                                        task {
                                                            if not child.HasExited then
                                                                child.Kill(true)

                                                                return! Galatea.TestSupport.TestWait.Exit(child)

                                                        }))
                                        }

                                    let creation =
                                        JsonSerializer.Serialize
                                            {| kind = "message"
                                               id = "old"
                                               session = "paused"
                                               workdir = root
                                               text = "notes"
                                               context_only = true |}

                                    let! first, firstOutput, firstError =
                                        run (
                                            creation
                                            + "\n"
                                            + """{"kind":"control","id":"pause","session":"paused","control":"pause"}"""
                                            + "\n"
                                        )

                                    Expect.equal first 0 firstError

                                    Expect.stringContains
                                        firstOutput
                                        "must be one of"
                                        "an unknown control answers a problem"

                                    let! completed, output, error = run "new work\n"
                                    Expect.equal completed 0 error

                                    return
                                        Expect.stringContains
                                            output
                                            "new work"
                                            "new work completes despite the unrelated paused Session"
                                }
                    }
                testCaseTask "standalone SIGTERM cancels an active request without waiting for its remote reply"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process regression"

                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")
                                    use provider = new Provider()
                                    configure data provider
                                    use child = start data root []
                                    let errors = child.StandardError.ReadToEndAsync()
                                    let output = child.StandardOutput.ReadToEndAsync()

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    child.StandardInput.WriteLine "hold-response"
                                                    child.StandardInput.Flush()

                                                    do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)


                                                    Expect.isFalse
                                                        (Fixtures.hasSharedHost data)
                                                        "no hidden shared host"

                                                    do! stopHost child
                                                    let! awaited67 = errors
                                                    Expect.equal child.ExitCode 0 (awaited67)

                                                    return
                                                        expectReleased
                                                            data
                                                            1
                                                            "shutdown saves history and releases ownership"
                                                })
                                            (fun () ->
                                                task {
                                                    provider.Release()

                                                    if not child.HasExited then
                                                        child.Kill(true)
                                                        do! Galatea.TestSupport.TestWait.Exit(child)

                                                    let! _ = output
                                                    return ()
                                                }))
                                }
                    } ] ]
