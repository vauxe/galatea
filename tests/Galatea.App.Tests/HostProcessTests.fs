module Galatea.App.HostProcessTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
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

let private start = Fixtures.startApp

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

let private withDirectory action =
    task {
        let root = TestPaths.temporaryPath "galatea-host-"

        Directory.CreateDirectory(root, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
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
  /bin/sh -c 'printf "%s\n" "$$" > "$1"; exec sleep 30' galatea-mcp-child "$3" </dev/null >/dev/null 2>&1 &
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

/// The store retains its Sessions and the application lock can be taken again.
let private expectReleased (data: string) expected message =
    use _claim = BackendDiscovery.claimSupervisor data |> Result.defaultWith failtest
    use store = agentStore data
    Expect.equal (store.Sessions().Length) expected message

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

                                        if List.head arguments <> "auth" then
                                            Expect.stringContains
                                                output
                                                "type /config"
                                                "help names the terminal configuration command"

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

                testCaseTask "a standalone process is refused before store creation when the supervisor lock is held"
                <| fun () ->
                    withDirectory (fun root ->
                        task {
                            use _claim = BackendDiscovery.claimSupervisor root |> Result.defaultWith failtest
                            let! code, output, errors = command root root []
                            Expect.equal code 2 "standalone process refused"
                            Expect.stringContains errors BackendDiscovery.supervisorBusy "lock refusal"
                            Expect.isEmpty output "refused launch starts no client"
                            Expect.isFalse (Directory.Exists(Config.storeDirectory root)) "store was never opened"
                        })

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
                                                   args = [ fixture; pid; mode; pid + ".child" ] |})

                                        File.WriteAllText(
                                            Path.Combine(data, "config.json"),
                                            JsonSerializer.Serialize

                                                {| mcp = mounts |}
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
                                                             |> List.collect (fun path -> [ path; path + ".child" ])) do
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
                                                             |> List.collect (fun path -> [ path; path + ".child" ])) do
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
                                    use provider = new MockProviderServer()

                                    File.WriteAllText(
                                        Path.Combine(data, "config.json"),
                                        JsonSerializer.Serialize

                                            {| providers = provider.Providers
                                               model = provider.ModelConfig
                                               mcp =
                                                [ {| prefix = "offline"
                                                     required = false
                                                     command = "/bin/sh"
                                                     args = [ fixture; owner; "bad"; owner + ".child" ] |} ] |}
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

                                                    client.Send
                                                        {| kind = "subscribe"
                                                           id = "sub-main"
                                                           session_id = "main" |}

                                                    let! ack = client.Until(hasId "sub-main")
                                                    Expect.equal (text "kind" ack) "subscribed" (ack.GetRawText())

                                                    let! receipt =
                                                        client.Message "local-after-optional-failure" "main" "hello"

                                                    let session = text "session" receipt

                                                    let! awaited32 =
                                                        client.Until(fun event ->
                                                            Galatea.Tui.ClientJson.assistantReply event
                                                            |> Option.exists (fun (owner, reply) ->
                                                                Some owner = Option.ofObj session
                                                                && reply = "Mock reply: hello"))

                                                    awaited32 |> ignore

                                                    Expect.equal
                                                        provider.RequestCount
                                                        1
                                                        "the local provider answered once"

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
                testCaseTask "an orderly host shutdown stops the MCP server and its child"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process observation"

                    withDirectory (fun root ->
                        task {
                            let data = Path.Combine(root, "data")
                            Directory.CreateDirectory data |> ignore
                            let script = Path.Combine(root, "mcp.sh")
                            File.WriteAllText(script, mcpFixtureScript)
                            let serverPid = Path.Combine(root, "server.pid")
                            let childPid = Path.Combine(root, "child.pid")

                            File.WriteAllText(
                                Path.Combine(data, "config.json"),
                                JsonSerializer.Serialize
                                    {| mcp =
                                        [ {| prefix = "fixture"
                                             command = "/bin/sh"
                                             args = [ script; serverPid; "busy"; childPid ] |} ] |}
                            )

                            use host = start data root [ "host" ]
                            let errors = host.StandardError.ReadToEndAsync()
                            let output = host.StandardOutput.ReadToEndAsync()

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                waitUntil "shared host starts" (fun () ->
                                                    Fixtures.hasSharedHost data || host.HasExited)

                                            if host.HasExited then
                                                let! diagnostics = errors
                                                failtestf "The host exited before it became ready: %s" diagnostics

                                            let pids =
                                                [ serverPid; childPid ] |> List.map (File.ReadAllText >> Int32.Parse)

                                            Expect.isTrue (List.forall alive pids) "the MCP processes are running"
                                            do! stopHost host
                                            let! diagnostics = errors
                                            Expect.equal host.ExitCode 0 diagnostics

                                            do!
                                                waitUntil "MCP processes terminate" (fun () ->
                                                    pids |> List.forall (alive >> not))

                                            let! _ = output
                                            return ()
                                        })
                                    (fun () -> stopHost host)
                        })
                testCaseTask "standalone EOF, signal, and host death stop sandboxed commands"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux PID namespace lifecycle"

                        for ending in [ "eof"; "signal"; "killed" ] do
                            do!
                                withDirectory (fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")
                                        let work = Path.Combine(root, "work")
                                        Directory.CreateDirectory work |> ignore
                                        let marker = Path.Combine(work, "command.ready")
                                        let held = Path.Combine(work, "command.lock")

                                        let command =
                                            "exec flock -F command.lock /bin/sh -c 'touch command.ready; exec sleep 60'"

                                        use provider = new MockProviderServer(command)
                                        provider.Configure data
                                        use host = start data work []
                                        let output = host.StandardOutput.ReadToEndAsync()
                                        let errors = host.StandardError.ReadToEndAsync()

                                        do!
                                            Galatea.TestSupport.withAsyncCleanup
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
                                                                File.Exists marker || host.HasExited)

                                                        Expect.isTrue
                                                            (File.Exists marker)
                                                            "the command starts in the sandbox"

                                                        Expect.isFalse
                                                            (Fixtures.lockReleased held)
                                                            "the command holds the file lock"

                                                        do!
                                                            waitUntil "model observed shell handle" (fun () ->
                                                                provider.RequestCount >= 2)

                                                        match ending with
                                                        | "eof" -> host.StandardInput.Close()
                                                        | "signal" -> kill (host.Id, 15) |> ignore
                                                        | _ -> host.Kill()

                                                        let! exited =
                                                            Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                                        Expect.isTrue exited "host exits within its cleanup wait"

                                                        if ending <> "killed" then
                                                            let! diagnostics = errors
                                                            Expect.equal host.ExitCode 0 diagnostics

                                                        do!
                                                            waitUntil "sandboxed command releases its lock" (fun () ->
                                                                Fixtures.lockReleased held)

                                                        let! _ = output
                                                        return ()
                                                    })
                                                (fun () -> stopHost host)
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
                                    use provider = new MockProviderServer()
                                    provider.Configure data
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
                                        { providerProfile = None
                                          instructions = None
                                          model = "echo"
                                          effort = None
                                          directory = root
                                          tools = Set.empty
                                          mode = PermissionMode.Ask }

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

                                        Expect.isTrue (Fixtures.hasSharedHost data) "one host serves the directory"
                                        let! code, _, errors = command data root []
                                        Expect.equal code 2 "a standalone host cannot open the same directory"
                                        Expect.stringContains errors BackendDiscovery.supervisorBusy "lock refusal"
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
                testCaseTask "status refuses an absent host and rejects unsupported arguments"
                <| fun () ->
                    withDirectory (fun root ->
                        task {
                            let data = Path.Combine(root, "data")
                            let! code, output, errors = command data root [ "status"; "--json" ]
                            Expect.equal code 2 "status requires a running host"
                            Expect.isEmpty output "no status snapshot"
                            Expect.isNonEmpty errors "the absent host is explained"
                            Expect.isFalse (Directory.Exists data) "status does not initialize an idle host"

                            for arguments in
                                [ [ "status"; "--other" ]
                                  [ "delete"; "--force" ]
                                  [ "delete"; "name"; "--other" ] ] do
                                let! code, output, errors = command data root arguments
                                Expect.equal code 2 "unsupported arguments are refused"
                                Expect.isEmpty output "usage goes to stderr"
                                Expect.stringContains errors "Usage: galatea" "usage describes the command"

                                Expect.isFalse
                                    (Directory.Exists data)
                                    "invalid commands leave application data untouched"
                        })

                testCaseTask "status JSON, watch shutdown, and delete use the running host"
                <| fun () ->
                    withDirectory (fun root ->
                        task {
                            let data = Path.Combine(root, "data")
                            Galatea.App.Common.AgentDirectory.initialize data

                            let child =
                                use store = agentStore data

                                let settings =
                                    { providerProfile = None
                                      instructions = None
                                      model = "stored-model"
                                      effort = None
                                      directory = root
                                      tools = Set.empty
                                      mode = PermissionMode.Ask }

                                let create (selector: string) parent =
                                    store.CreateSession(
                                        settings,
                                        parent,
                                        None,
                                        DateTimeOffset.UtcNow,
                                        ?id =
                                            (if parent.IsNone then
                                                 Some(Galatea.App.Backend.Selectors.session selector)
                                             else
                                                 None),
                                        ?selector = (if parent.IsNone then Some selector else None)
                                    )
                                    |> Result.defaultWith failtest

                                let active = create "active" None
                                let child = create "" (Some active.id)
                                let archived = create "archived" None

                                store.UpdateSession(archived.id, fun session -> { session with closed = true })
                                |> ignore

                                create "extra" None |> ignore
                                let (SessionId child) = child.id
                                child

                            use host = start data root [ "host" ]
                            let errors = host.StandardError.ReadToEndAsync()
                            let hostOutput = host.StandardOutput.ReadToEndAsync()

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                waitUntil "host listens" (fun () ->
                                                    host.HasExited || Fixtures.hasSharedHost data)

                                            if host.HasExited then
                                                let! error = errors
                                                failtestf "The host exited before listening: %s" error

                                            let! code, output, error = command data root [ "status"; "--json" ]
                                            Expect.equal code 0 error
                                            let lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                            Expect.hasLength lines 1 "status prints one compact snapshot"
                                            let snapshot = parse lines[0]

                                            Expect.equal
                                                (snapshot.GetProperty("pid").GetInt32())
                                                host.Id
                                                "the running host's PID"

                                            let sessions =
                                                snapshot.GetProperty("sessions").EnumerateArray() |> Seq.toList

                                            Expect.hasLength
                                                sessions
                                                3
                                                "status includes the open parent, child, and other root"

                                            let parent =
                                                sessions
                                                |> List.find (fun session -> text "selector" session = "active")

                                            let child =
                                                sessions |> List.find (fun session -> text "session" session = child)

                                            Expect.equal
                                                (text "parent" child)
                                                (text "session" parent)
                                                "the JSON identifies the parent"

                                            let! code, output, error = command data root [ "status" ]
                                            Expect.equal code 0 error

                                            Expect.stringContains
                                                output
                                                ("Host PID " + string host.Id)
                                                "human-readable host facts"

                                            Expect.stringContains
                                                output
                                                ("\n  " + text "session" child)
                                                "child is indented"

                                            use watch = start data root [ "status"; "--json"; "--watch" ]
                                            let watchErrors = watch.StandardError.ReadToEndAsync()

                                            do!
                                                Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            use deadline =
                                                                new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                                                            let! first =
                                                                watch.StandardOutput.ReadLineAsync(deadline.Token)

                                                            let! next =
                                                                watch.StandardOutput.ReadLineAsync(deadline.Token)

                                                            let first, next =
                                                                parse (nonNull first), parse (nonNull next)

                                                            Expect.equal
                                                                (text "instance" first)
                                                                (text "instance" next)
                                                                "same host during watch"

                                                            Expect.isGreaterThan
                                                                (next.GetProperty("uptime_ms").GetInt64())
                                                                (first.GetProperty("uptime_ms").GetInt64())
                                                                "watch refreshes the facts"

                                                            Expect.equal
                                                                (kill (watch.Id, 15))
                                                                0
                                                                "send SIGTERM to watch"

                                                            do! watch.WaitForExitAsync(deadline.Token)
                                                            let! error = watchErrors
                                                            Expect.equal watch.ExitCode 0 error
                                                        })
                                                    (fun () -> stopHost watch)

                                            let! code, _, error = command data root [ "delete"; "active" ]
                                            Expect.equal code 2 "open tree requires force"

                                            Expect.stringContains
                                                error
                                                "still open or active"
                                                "the live refusal is explained"

                                            let! code, output, error = command data root [ "delete"; "archived" ]
                                            Expect.equal code 0 error

                                            Expect.stringContains
                                                output
                                                "Deleted archived (1 Session(s) removed)."
                                                "closed deletion confirmed"

                                            let! code, output, error =
                                                command data root [ "delete"; "--force"; "active" ]

                                            Expect.equal code 0 error

                                            Expect.stringContains
                                                output
                                                "Deleted active (2 Session(s) removed)."
                                                "forced subtree deletion confirmed"

                                            let! code, output, error =
                                                command data root [ "delete"; "extra"; "--force" ]

                                            Expect.equal code 0 error

                                            Expect.stringContains
                                                output
                                                "Deleted extra (1 Session(s) removed)."
                                                "trailing force flag accepted"

                                            let! code, output, error = command data root [ "status"; "--json" ]
                                            Expect.equal code 0 error

                                            Expect.equal
                                                ((parse output).GetProperty("sessions").GetArrayLength())
                                                0
                                                "deleted Sessions disappear"
                                        })
                                    (fun () -> stopHost host)

                            let! error = errors
                            Expect.equal host.ExitCode 0 error
                            let! _ = hostOutput
                            return ()
                        })

                testCaseTask "standalone script EOF includes the final reply and releases the supervisor lock"
                <| fun () ->
                    task {
                        return!
                            withDirectory
                            <| fun root ->
                                task {
                                    let data = Path.Combine(root, "data")
                                    use provider = new MockProviderServer()
                                    provider.Configure data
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
                                                        "standalone never creates a host socket"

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
                                    use provider = new MockProviderServer()
                                    provider.Configure data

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
                                    use provider = new MockProviderServer()
                                    provider.Configure data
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
                                                            "shutdown saves history and releases the supervisor lock"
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
