module Galatea.Tests.CliTests

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea
open Galatea.Cli
open Galatea.Engine
open Galatea.Server
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture

let private parsing =
    testList
        "unit.cli"
        [
            test "all print options preserve ordering and authority" {
                let options =
                    parse
                        [|
                            "-p"
                            "--session"
                            "sid"
                            "--agent"
                            "writer"
                            "--cwd"
                            "/srv"
                            "--add-dir"
                            "--ro"
                            "a"
                            "--add-dir"
                            "b"
                            "-i"
                            "a.png"
                            "--image"
                            "b.png"
                            "--model"
                            "m"
                            "--fallback-model"
                            "a,b"
                            "--readonly"
                            "--autonomy"
                            "ask"
                            "--max-tokens"
                            "9999999999"
                            "--max-time"
                            "1.5m"
                            "--output-format"
                            "stream-json"
                            "--json-schema"
                            "schema.json"
                            "--no-daemon"
                            "--remote"
                            "https://host"
                            "--token-file"
                            "/tmp/token"
                            "-"
                        |]
                    |> ok

                match options with
                | Print(Remote(url, TokenSource.File file), p) ->
                    Expect.equal url.Host "host" "server"
                    Expect.equal file "/tmp/token" "token file"

                    Expect.equal
                        p.session
                        (Resume(
                            "sid",
                            [
                                Setting.Model "m"
                                Setting.Autonomy Autonomy.Ask
                                Setting.Plan true
                                Setting.AddDir("a", true)
                                Setting.AddDir("b", false)
                            ],
                            Some "/srv",
                            Some "writer"
                        ))
                        "settings"

                    Expect.equal p.prompt (Some "-") "stdin"
                    Expect.equal p.format StreamJson "stream"
                    Expect.equal p.images [ "a.png"; "b.png" ] "media"
                    Expect.equal p.schema (Some "schema.json") "schema"
                    Expect.equal p.fallbackModels [ "a"; "b" ] "fallbacks"
                    Expect.equal p.maxTime (Some(TimeSpan.FromSeconds 90.)) "duration"
                    Expect.equal p.maxTokens (Some 9999999999L) "int64"
                | _ -> failtest "expected remote print"
            }
            test "new remote sessions have server-side paths and no local environment" {
                match
                    parse
                        [|
                            "--agent"
                            "writer"
                            "--cwd"
                            "/srv"
                            "--remote"
                            "https://host"
                            "--no-alt-screen"
                            "--readonly"
                            "--model"
                            "m"
                            "--autonomy"
                            "full"
                        |]
                    |> ok
                with
                | Interactive(Remote(_, TokenSource.Default), Create s, true) ->
                    Expect.equal s.env Map.empty "no local path"

                    Expect.equal
                        (s.cwd, s.template, s.readOnly, s.autonomy, s.model)
                        ("/srv", Some "writer", true, Some Autonomy.Full, Some "m")
                        "creation"
                | _ -> failtest "expected interactive"
            }
            test "local cwd resolves symlinks and additional directories use the caller's directory" {
                use tmp = new TempDir()
                let dir = tmp.Dir "repo"
                let link = Directory.CreateSymbolicLink(tmp.Path "alias", dir)
                let cwd = HostPaths.resolveRealPath dir |> ok
                let extra = Path.GetFullPath "relative"

                for resume in [ []; [ "--session"; "sid" ] ] do
                    let flags = [ "-p"; "--cwd"; link.FullName + "/"; "--add-dir"; "--ro"; "relative" ]

                    match parse (Array.ofList (flags @ resume)) |> ok with
                    | Print(Local, { session = Create spec }) ->
                        Expect.equal (spec.cwd, spec.addDirs) (cwd, [ extra, true ]) "creation"
                    | Print(Local,
                            {
                                session = Resume("sid", settings, path, _)
                            }) -> Expect.equal (path, settings) (Some cwd, [ Setting.AddDir(extra, true) ]) "resume"
                    | _ -> failtest "expected local print"
            }
            test "IPv6 loopback permits an ephemeral port only in the foreground" {
                for port, flags in [ 8080, []; 0, [ "--foreground" ] ] do
                    let args = [ "server"; "start"; "--listen"; $"[::1]:{port}" ] @ flags

                    match parse (Array.ofList args) |> ok with
                    | Server(Start(_, listener)) ->
                        Expect.equal listener.endpoint (Some(IPEndPoint(IPAddress.IPv6Loopback, port))) "listener"
                    | _ -> failtest "expected server start"
            }
            test "background worktree" {
                match
                    parse
                        [|
                            "--bg"
                            "--agent"
                            "writer"
                            "--cwd"
                            "/tmp"
                            "--model"
                            "m"
                            "--autonomy"
                            "auto"
                            "--worktree"
                            "do work"
                        |]
                    |> ok
                with
                | Background(Local, s, "do work") -> Expect.isTrue s.worktree "worktree"
                | _ -> failtest "expected background"
            }
            for args, cmd in
                [
                    [ "agents" ], Agents Local
                    [ "attach"; "id" ], Interactive(Local, Resume("id", [], None, None), false)
                    [ "logs"; "id"; "--follow" ], Logs(Local, "id", true)
                    [ "stop"; "id"; "--delete" ], StopSession(Local, "id", true)
                    [ "stop"; "id" ], StopSession(Local, "id", false)
                    [
                        "server"
                        "start"
                        "--foreground"
                        "--listen"
                        "127.0.0.1:8080"
                        "--token-file"
                        "secret"
                    ],
                    Server(
                        Start(
                            true,
                            {
                                endpoint = Some(IPEndPoint(IPAddress.Loopback, 8080))
                                tokenFile = Some "secret"
                            }
                        )
                    )
                    [ "server"; "status" ], Server Status
                    [ "server"; "stop"; "--if-idle" ], Server(Stop true)
                    [ "server"; "restart" ], Server(Restart { endpoint = None; tokenFile = None })
                    [ "schedules"; "list" ], Schedules(Local, ScheduleOp.List)
                    [ "schedules"; "run"; "x" ], Schedules(Local, ScheduleOp.Run "x")
                    [ "schedules"; "remove"; "x" ], Schedules(Local, ScheduleOp.Remove "x")
                    [ "auth"; "login"; "account.json" ], Auth(Login, Some "account.json")
                    [ "auth"; "status" ], Auth(AuthStatus, None)
                    [ "auth"; "logout" ], Auth(Logout, None)
                    [ "setup" ], Setup
                    [ "doctor" ], Doctor
                    [ "clean" ], Clean Prune
                    [ "clean"; "--all" ], Clean All
                    [ "clean"; "--session"; "s" ], Clean(Delete "s")
                ] do
                test (String.concat " " args) { Expect.equal (parse (Array.ofList args)) (Ok cmd) "parsed command" }
            test "valid cron and once" {
                for trigger in [ [ "--cron"; "* * * * *" ]; [ "--once"; "2099-01-01T00:00:00Z" ] ] do
                    let args =
                        [
                            "schedules"
                            "add"
                            "--id"
                            "x"
                            "--readonly"
                            "--model"
                            "local"
                            "--agent"
                            "writer"
                        ]
                        @ trigger
                        @ [ "prompt" ]

                    Expect.isOk (parse (Array.ofList args)) "valid"
            }
            test "invalid flags, ambiguous commands and invalid limits" {
                for args in
                    [
                        "--ro dir"
                        "-p --add-dir --ro"
                        "-p --max-time -2s"
                        "-p --max-tokens 0"
                        "-p --output-format yaml hi"
                        "-p --autonomy bad"
                        "--bg"
                        "--agent --readonly"
                        "--model a --model b"
                        "-p --token tok hi"
                        "--remote http://example.org"
                        "--remote https://host --token a --token-file b"
                        "--remote https://host --token literal"
                        "server start --listen 0.0.0.0:80"
                        "server start --listen [::1]:0"
                        "server restart --listen 127.0.0.1:0"
                        "server restart --foreground"
                        "server status --if-idle"
                        "agents --follow"
                        "stop ../a"
                        "logs"
                        "attach a b"
                        "auth bogus"
                        "setup more"
                        "doctor --all"
                        "clean --session a --all"
                        "schedules add --id name hi"
                        "schedules add --once 2099-01-01 --cron bad --id name hi"
                        "schedules add --cron bad --id name hi"
                        "schedules add --once bad --id name hi"
                        "--no-alt-screen -p hi"
                        "--wat"
                    ] do
                    Expect.isError (parse (args.Split ' ')) args
            }
        ]

let private invoke home args (stdin: string) =
    task {
        let info =
            ProcessStartInfo(
                Path.Combine(AppContext.BaseDirectory, "galatea"),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        info.Environment["GALATEA_HOME"] <- home
        info.Environment.Remove "GALATEA_SERVER_TOKEN" |> ignore
        List.iter info.ArgumentList.Add args
        use child = new Process(StartInfo = info)
        Expect.isTrue (child.Start()) "start Galatea"
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

        try
            let stdout = child.StandardOutput.ReadToEndAsync deadline.Token
            let stderr = child.StandardError.ReadToEndAsync deadline.Token
            do! child.StandardInput.WriteAsync stdin
            child.StandardInput.Close()
            do! child.WaitForExitAsync deadline.Token
            let! output = stdout
            let! errors = stderr
            return child.ExitCode, output.TrimEnd(), errors
        finally
            if not child.HasExited then
                child.Kill true
    }

let private run home expected args =
    task {
        let! code, text, error = invoke home args ""
        Expect.equal code expected (String.concat " " args + "\n" + text + "\n" + error)
        return text
    }

let private provider (tmp: TempDir) =
    let server, url = LoopbackHttp.listenHttp ()

    let config =
        sprintf
            """{"providers":[{"name":"fake","kind":"openai","baseUrl":"%s","apiKey":"fixture"}],
        "models":[{"name":"main","provider":"fake","model":"mock"}],"defaultModel":"main","autonomy":"full"}"""
            url
        |> bytes
        |> Config.parseConfig
        |> ok

    Config.saveConfigAtomic tmp.Root config
    server, config

let private finish =
    "event: response.completed\ndata: {\"response\":{\"usage\":{\"input_tokens\":3,\"output_tokens\":2}}}\n\n"

let private answer text =
    sprintf "event: response.output_text.delta\ndata: {\"delta\":\"%s\"}\n\n" text
    + finish

let private call name args =
    sprintf
        "event: response.output_item.done\ndata: {\"item\":{\"type\":\"function_call\",\"call_id\":\"c1\",\"name\":\"%s\",\"arguments\":\"%s\"}}\n\n"
        name
        args
    + finish

let private exchange server response =
    task {
        let! req = accept server
        let! body = readBody req
        reply req 200 "text/event-stream" response
        return body
    }

let private field name (json: JsonElement) =
    json.GetProperty(name: string).GetString() |> nonNull

let private number name (json: JsonElement) =
    json.GetProperty(name: string).GetInt64()

let private printTests =
    testList
        "e2e.cli"
        [
            testCaseTask "detached server starts, reports status, restarts and stops when idle"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Root
                    let! _ = run home 0 [ "server"; "start" ]
                    let socket = tmp.Path "server.sock"

                    do!
                        TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    let! status = run home 0 [ "server"; "status" ]
                                    Expect.stringContains status "activeSessions=0" "idle"
                                    let! _ = run home 0 [ "server"; "restart" ]
                                    let! status = run home 0 [ "server"; "status" ]
                                    Expect.stringContains status "draining=False" "ready again"
                                    let! _ = run home 0 [ "server"; "stop"; "--if-idle" ]
                                    Expect.isFalse (File.Exists socket) "removed socket"

                                    do
                                        use _released = UnixFileStatus.tryAcquireLock (tmp.Path "server.lock") |> ok
                                        ()

                                    let! _ = run home 1 [ "server"; "status" ]

                                    // Clients launching at once should converge on the winning daemon.
                                    let! lists = Task.WhenAll [| for _ in 1..3 -> run home 0 [ "agents" ] |]

                                    for list in lists do
                                        Expect.stringContains list "active children" "connected"

                                    let! _ = run home 0 [ "server"; "stop"; "--if-idle" ]
                                    ()
                                })
                            (fun () ->
                                task {
                                    if File.Exists socket then
                                        let! _ = invoke home [ "server"; "stop" ] ""
                                        ()
                                })
                }
            testCaseTask "a competing submission between snapshot and input is refused without steering"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, config = provider tmp
                    use _listener = server
                    use engine = new SessionEngine(tmp.Root, config)
                    use! _host = Host.StartAsync(tmp.Root, engine)
                    let client = Client.connectUnix tmp.Root
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                    let ct = timeout.Token

                    let! created =
                        client.createSession
                            { ServerTests.create tmp.Root with
                                model = None
                            }
                            ct

                    let id = created.meta.id

                    let competing =
                        { client with
                            sendCommand =
                                fun session command token ->
                                    task {
                                        let! first =
                                            client.sendCommand session (SessionCommand.UserInput("winner", [])) token

                                        Expect.equal first CommandReply.Accepted "competing turn started"
                                        return! client.sendCommand session command token
                                    }
                        }

                    match parse [| "-p"; "--session"; id; "loser" |] |> ok with
                    | Print(_, options) ->
                        let! code = Cli.print options competing None ct
                        Expect.equal code 3 "racing input refused"

                        let! busy =
                            Cli.print
                                { options with format = StreamJson }
                                (InProcessEngineClient.create engine)
                                (Some engine)
                                ct

                        Expect.equal busy 3 "direct reader did not wait for the competing turn"
                    | _ -> failtest "expected print"

                    let! direct =
                        run
                            tmp.Root
                            3
                            [
                                "-p"
                                "--no-daemon"
                                "--output-format"
                                "stream-json"
                                "--session"
                                id
                                "locked"
                            ]

                    Expect.equal (JsonElement.Parse direct |> field "outcome") "SessionBusy" "busy before subscription"
                    let! _ = exchange server (answer "won")
                    let! state = ServerTests.idle client id
                    Expect.equal state.entries.Length 2 "only the winner was accepted"
                }
            testCaseTask "a model refusal named SessionBusy is a failed turn"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, _ = provider tmp
                    use _listener = server
                    let work = run tmp.Root 1 [ "-p"; "--output-format"; "stream-json"; "question" ]

                    let! _ =
                        exchange
                            server
                            ("event: response.refusal.delta\ndata: {\"delta\":\"SessionBusy\"}\n\n" + finish)

                    let! output = work
                    Expect.equal (JsonElement.Parse output |> field "outcome") "Failed" "model text is not admission"
                }
            testCaseTask "connected print denies a child approval, continues the root and settles a root gate"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, config = provider tmp
                    use _listener = server
                    let engine = new SessionEngine(tmp.Root, config)

                    use! _host =
                        Host.StartAsync(tmp.Root, engine, binaryHash = LocalServer.binaryHash.Value)

                    let client = Client.connectUnix tmp.Root
                    let ct = CancellationToken.None

                    use workspace = new TempDir()

                    let! s =
                        client.createSession
                            { ServerTests.create workspace.Root with
                                model = None
                            }
                            ct

                    let id = s.meta.id

                    let print code text =
                        run tmp.Root code [ "-p"; "--session"; id; text ]

                    let child = print 0 "delegate"

                    let! _ =
                        exchange
                            server
                            (ServerTests.calls
                                [
                                    "agent", """{"op":"spawn","name":"worker","task":"pending"}"""
                                    "agent", """{"op":"wait","mode":"all"}"""
                                ])

                    let! _ = exchange server (ServerTests.calls [ ServerTests.shell ])
                    let! denied = exchange server (answer "worker done")
                    Expect.stringContains denied "[Approval required]" "child refusal"
                    let! root = exchange server (answer "root done")
                    Expect.stringContains root "worker done" "parent resumed"
                    let! text = child
                    Expect.equal text "root done" "parent finished"

                    let approval = print 2 "ask"

                    let! _ =
                        exchange server (ServerTests.calls [ "ask_user", """{"prompt":"continue?"}""" ])

                    let! _ = approval
                    let! settled = client.getHistory id 0L ct
                    Expect.equal settled.status SessionStatus.Idle "settled on return"
                    Expect.isEmpty settled.pendingApprovals "no suspended root"
                    let retry = print 0 "immediate retry"
                    let! _ = exchange server (answer "retried")
                    let! text = retry
                    Expect.equal text "retried" "immediate retry admitted"
                }
            testCaseTask "connected print sends max-time and the server settles even without a client cancel"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, config = provider tmp
                    use _listener = server
                    use engine = new SessionEngine(tmp.Root, config)
                    use! _host = Host.StartAsync(tmp.Root, engine)
                    let client = Client.connectUnix tmp.Root
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let ct = timeout.Token

                    let! session =
                        client.createSession
                            { ServerTests.create tmp.Root with
                                model = None
                            }
                            ct

                    let id = session.meta.id
                    let mutable submitted = None

                    let connected =
                        { client with
                            sendCommand =
                                fun session command token ->
                                    // Only the server's own deadline can stop the pending provider call.
                                    if command.IsCancel then
                                        Task.FromResult(CommandReply.Refused "Cancel not delivered.")
                                    else
                                        submitted <- Some command
                                        client.sendCommand session command token
                        }

                    match parse [| "-p"; "--session"; id; "--max-time"; "1s"; "question" |] |> ok with
                    | Print(_, options) ->
                        let work = Cli.print options connected None ct
                        let! req = accept server
                        let! _ = readBody req
                        let! steer = client.sendCommand id (SessionCommand.Steer "more") ct
                        Expect.isTrue steer.IsRefused "headless turns reject guidance"
                        let! code = work.WaitAsync(ct)
                        Expect.equal code 4 "max-time expired"
                        let! state = client.getHistory id 0L ct
                        Expect.equal state.status SessionStatus.Idle "settled before exit"

                        let expected =
                            {
                                sessionId = id
                                prompt = "question"
                                media = []
                                maxTime = Some(TimeSpan.FromSeconds 1.)
                                jsonSchema = None
                                maxTokens = None
                                fallbackModels = []
                            }

                        Expect.equal submitted (Some(SessionCommand.Print expected)) "server deadline"
                    | _ -> failtest "expected print"
                }
            testCaseTask "connected cancellation settles even when the cancel reply is lost"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, config = provider tmp
                    use _listener = server
                    use engine = new SessionEngine(tmp.Root, config)
                    let client = InProcessEngineClient.create engine

                    let! s =
                        client.createSession
                            { ServerTests.create tmp.Root with
                                model = None
                            }
                            CancellationToken.None

                    let id = s.meta.id
                    let mutable printed = false

                    let lostReply =
                        { client with
                            sendCommand =
                                fun session command ct ->
                                    task {
                                        if command.IsPrint then
                                            printed <- true

                                        let! reply = client.sendCommand session command ct

                                        if command.IsCancel then
                                            raise (Net.Http.HttpRequestException "lost cancel reply")

                                        return reply
                                    }
                        }

                    match parse [| "-p"; "--session"; id; "cancel" |] |> ok with
                    | Print(_, options) ->
                        use cancel = new CancellationTokenSource()
                        let work = Cli.print options lostReply None cancel.Token
                        let! req = accept server
                        let! _ = readBody req
                        cancel.Cancel()
                        let! code = work.WaitAsync(TimeSpan.FromSeconds 7.)
                        Expect.isTrue printed "plain -p uses a headless turn"
                        Expect.equal code 4 "cancellation retained"
                        let! state = client.getHistory id 0L CancellationToken.None
                        Expect.equal state.status SessionStatus.Idle "settled before exit"
                    | _ -> failtest "expected print"
                }
            testCaseTask "stdin, text, JSON, file schema correction and token accounting"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, _ = provider tmp
                    use _listener = server

                    for prompt in [ []; [ "-" ] ] do
                        let work = invoke tmp.Root ("-p" :: prompt) "sent via stdin"
                        let! body = exchange server (answer "hello")
                        Expect.stringContains body "sent via stdin" "prompt"
                        let! code, text, err = work
                        Expect.equal (code, text) (0, "hello") err

                    let path = tmp.Write "schema.json" """{"type":"integer","minimum":2}"""

                    let work =
                        run tmp.Root 0 [ "-p"; "--json-schema"; path; "--output-format"; "json"; "question" ]

                    let! body = exchange server (answer "1")
                    Expect.stringContains body "json_schema" "structured request"
                    let! correction = exchange server (answer "3")
                    Expect.stringContains correction "Correct the preceding answer" "correction"
                    let! output = work
                    let result = JsonElement.Parse output

                    Expect.equal
                        (field "text" result, field "outcome" result, number "spentTokens" result)
                        ("3", "Finished", 10L)
                        "result"

                    Expect.isTrue
                        (Directory.Exists(tmp.Path("sessions/" + field "sessionId" result)))
                        "persistent session"
                }
            testCaseTask "image input and standalone line interaction"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, _ = provider tmp
                    use _listener = server

                    let image =
                        Path.Combine(AppContext.BaseDirectory, "Golden", "companion", "pose.png")

                    let work = run tmp.Root 0 [ "-p"; "-i"; image; "describe" ]
                    let! body = exchange server (answer "picture")
                    Expect.stringContains body "input_image" "image forwarded"
                    let! output = work
                    Expect.equal output "picture" "answer"

                    let interactive =
                        invoke tmp.Root [ "--no-daemon"; "--no-alt-screen" ] "one line\n/exit\n"

                    let! body = exchange server (answer "interactive reply")
                    Expect.stringContains body "one line" "prompt"
                    let! code, text, err = interactive
                    Expect.equal (code, text) (0, "interactive reply") err
                }
            testCaseTask "configuration failure still emits one JSON result"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    tmp.Write "config.json" "{" |> ignore
                    let! output = run tmp.Root 1 [ "-p"; "--output-format"; "json"; "test" ]
                    let value = JsonElement.Parse output
                    Expect.equal (field "outcome" value, number "spentTokens" value) ("Failed", 0L) "startup failure"
                }
            testCaseTask "stream-json includes tool start, finish, delta and final result"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, _ = provider tmp
                    use _listener = server
                    let work = run tmp.Root 0 [ "-p"; "--output-format"; "stream-json"; "question" ]
                    let! _ = exchange server (call "note" """{\"content\":\"saved\"}""")
                    let! _ = exchange server (answer "done")
                    let! output = work
                    let events = output.Split('\n') |> Array.map (fun s -> JsonElement.Parse s)

                    Expect.equal
                        (Array.map (field "type") events)
                        [| "tool-started"; "tool-finished"; "delta"; "outcome" |]
                        "lifecycle"

                    Expect.equal (field "text" events[2]) "done" "delta"
                    Expect.equal (number "spentTokens" (Array.last events)) 10L "terminal cost"
                }
            for code, outcome, extra, response in
                [
                    1, "Failed", [], "event: response.refusal.delta\ndata: {\"delta\":\"no\"}\n\n" + finish
                    2, "NeedsUser", [], call "ask_user" """{\"prompt\":\"confirm?\"}"""
                    4, "Exhausted", [ "--max-tokens"; "5"; "--json-schema"; """{"type":"integer"}""" ], answer "invalid"
                ] do
                testCaseTask ("headless " + outcome)
                <| fun () ->
                    task {
                        use tmp = new TempDir()
                        let server, _ = provider tmp
                        use _listener = server

                        let work =
                            run tmp.Root code ([ "-p"; "--output-format"; "json"; "question" ] @ extra)

                        let! _ = exchange server response
                        let! output = work
                        Expect.equal (JsonElement.Parse output |> field "outcome") outcome "exit mapping"
                    }
            for format in [ "json"; "stream-json" ] do
                testCaseTask $"max-time cancels an outstanding {format} request"
                <| fun () ->
                    task {
                        use tmp = new TempDir()
                        let server, _ = provider tmp
                        use _listener = server

                        let work =
                            run tmp.Root 4 [ "-p"; "--output-format"; format; "--max-time"; "1s"; "question" ]

                        let! _ = accept server
                        let! output = work
                        Expect.equal (JsonElement.Parse output |> field "outcome") "Cancelled" "cancel"
                    }
        ]

let private administration =
    testList
        "integration.cli"
        [
            test "explicit files follow parent aliases but confined files reject symlinks" {
                use tmp = new TempDir()
                let dir = tmp.Dir "real"
                let file = tmp.Write "real/input" "ok"
                let link = Directory.CreateSymbolicLink(tmp.Path "alias", dir)
                use stream = SafeFs.openFile (Path.Combine(link.FullName, "input"))
                Expect.equal (BoundedIO.readOpenFile 10 "test" stream) "ok"B "parent alias"

                let rejects openFile =
                    Expect.throwsT<IOException>
                        (fun () -> use _stream: FileStream = openFile () in ())
                        "expected IOException"

                for path in [ ""; "/" ] do
                    rejects (fun () -> SafeFs.openFile path)

                rejects (fun () -> SafeFs.openUnderRoot tmp.Root "alias/input")
                let leaf = File.CreateSymbolicLink(tmp.Path "real/leaf", file)
                rejects (fun () -> SafeFs.openFile leaf.FullName)
                rejects (fun () -> SafeFs.openUnderRoot tmp.Root "real/leaf")
            }
            testCaseTask "doctor handles a binary provider key without exposing the file contents"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let config = ServerTests.config "http://127.0.0.1/"

                    let provider =
                        { config.providers.Head with
                            apiKey = None
                            keyFile = Some "broken"
                        }

                    Config.saveConfigAtomic tmp.Root { config with providers = [ provider ] }
                    let path = tmp.Write "keys/broken" "key"
                    File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)
                    File.WriteAllBytes(path, [| 0xffuy; 0xfeuy |])
                    let! report = run tmp.Root 1 [ "doctor" ]
                    Expect.stringContains report "provider local credentials  failed" "bad key"
                    File.WriteAllText(path, "valid")
                    let! healthy = run tmp.Root 0 [ "doctor" ]
                    Expect.stringContains healthy "provider local credentials  ok" "valid key"
                }
            for scenario, deltas in
                [
                    "ends a streaming line once for consecutive board posts", [ ServerEvent.Delta("root", "partial") ]
                    "keeps interleaved child streams out of root output",
                    [
                        ServerEvent.Delta("worker-1", "before")
                        ServerEvent.Delta("root", "par")
                        ServerEvent.Delta("worker-2", "between")
                        ServerEvent.Delta("root", "tial")
                        ServerEvent.Delta("worker-1", "after")
                    ]
                ] do
                testSequenced
                <| testCaseTask ("logs --follow " + scenario) (fun () ->
                    task {
                        use tmp = new TempDir()
                        use engine = new SessionEngine(tmp.Root, ServerTests.config "http://127.0.0.1/")
                        let client = InProcessEngineClient.create engine
                        let ct = CancellationToken.None
                        let! session = client.createSession (ServerTests.create (tmp.Dir "repo")) ct
                        let id = session.meta.id
                        let! snapshot = client.getHistory id 0L ct

                        for text in [ "one"; "two" ] do
                            let! _ = client.sendCommand id (SessionCommand.BoardPost([], text)) ct
                            ()

                        let! posts = client.getBoard id 0L ct

                        let subscribe _ _ _ =
                            [
                                ServerEvent.Snapshot snapshot
                                yield! deltas
                                yield! List.map ServerEvent.BoardPosted posts
                            ]
                            |> System.Linq.AsyncEnumerable.ToAsyncEnumerable

                        let follow () =
                            task {
                                let! _ = Cli.logs { client with subscribe = subscribe } id true ct
                                ()
                            }

                        use output = new StringWriter()
                        let original = Console.Out

                        try
                            Console.SetOut output
                            do! TestSupport.throwsTask<EndOfStreamException> follow "end of fixture"
                        finally
                            Console.SetOut original

                        Expect.equal
                            (output.ToString())
                            "partial\nBoard #1 · user · one\nBoard #2 · user · two\n"
                            "no blank line"
                    })
            testCaseTask "stream-json returns on pre-start media validation failure"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use engine = new SessionEngine(tmp.Root, Config.parseConfig "{}"B |> ok)
                    let client = InProcessEngineClient.create engine
                    let path = tmp.Write "input" "not an image"

                    let invalid: Galatea.Core.MediaRef =
                        {
                            fileId = "invalid"
                            bytes = 1L
                            mimeType = "image/png"
                        }

                    let client =
                        { client with
                            uploadMedia = fun _ _ _ -> Task.FromResult invalid
                        }

                    match parse [| "-p"; "--output-format"; "stream-json"; "-i"; path; "invalid" |] |> ok with
                    | Print(_, options) ->
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 3.)
                        let! code = Cli.print options client (Some engine) deadline.Token
                        Expect.equal code 1 "validation failed without a completion event"
                        Expect.isFalse deadline.IsCancellationRequested "did not wait for cancellation"
                    | _ -> failtest "expected print"
                }
            testCaseTask "bootstrap is private and repeatable, clean skips locked staging"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Path "home"
                    let! created = run home 0 [ "setup" ]
                    Expect.stringContains created "Set OPENAI_API_KEY to start." "redirected input used defaults"
                    Expect.equal (mode home, mode (Path.Combine(home, "config.json"))) (0o700, 0o600) "owner only"
                    let! auth = run home 0 [ "auth"; "status" ]
                    Expect.equal auth "Signed out" "empty auth store"
                    let original = Config.loadConfig home |> ok
                    let! reused = run home 0 [ "setup" ]
                    Expect.equal reused $"Using existing {home}/config.json" "existing config acknowledged"
                    Expect.equal (Config.loadConfig home |> ok) original "existing config retained"
                    Config.ensurePrivateDir (tmp.Path "home/sessions/.staging-abandoned")
                    Config.ensurePrivateDir (tmp.Path "home/sessions/.staging-active")
                    let _ = tmp.Write "home/sessions/.staging-abandoned/lock" ""
                    let live = tmp.Write "home/sessions/.staging-active/lock" ""
                    use _lease = UnixFileStatus.tryAcquireLock live |> ok
                    let! _ = run home 0 [ "clean"; "--all" ]
                    Expect.isFalse (Directory.Exists(tmp.Path "home/sessions/.staging-abandoned")) "unlocked"
                    Expect.isTrue (File.Exists live) "locked"
                }
            testCaseTask "clean prunes a managed orphan and preserves a dirty checkout"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo

                    let create name =
                        Agents.createWorktree
                            tmp.Root
                            repo
                            name
                            None
                            (Config.currentLaunchEnv ())
                            CancellationToken.None

                    let! first = create "orphan"
                    let! second = create "dirty"
                    let clean, dirty = ok first, ok second
                    let data = Path.Combine(dirty.path, "unsaved")
                    File.WriteAllText(data, "keep")
                    let! _ = run tmp.Root 0 [ "clean"; "--all" ]
                    Expect.isTrue (Directory.Exists clean.path) "new checkout may still be acquiring an owner"

                    for tree in [ clean; dirty ] do
                        Directory.SetLastWriteTimeUtc(tree.path, DateTime.UtcNow.AddHours(-2.))

                    let! _ = run tmp.Root 0 [ "clean" ]
                    Expect.isFalse (Directory.Exists clean.path) "orphan removed"
                    Expect.equal (File.ReadAllText data) "keep" "dirty retained"
                }
            testCaseTask "clean --all skips a live lease and retains a clean-looking checkout with commits"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    let ct = CancellationToken.None

                    let! session =
                        task {
                            use engine = new SessionEngine(tmp.Root, Config.parseConfig "{}"B |> ok)

                            let! created =
                                engine.CreateSession(
                                    { ServerTests.create repo with
                                        worktree = true
                                    },
                                    ct
                                )

                            let! _ = run tmp.Root 0 [ "clean"; "--all" ]
                            Expect.isTrue (Directory.Exists created.meta.cwd) "active lock"
                            let tree = created.meta.worktree.Value
                            do! AgentsTests.importRevision tree.path tree.branch $"from refs/heads/{tree.branch}^0\n"
                            return created.meta
                        }

                    Expect.isTrue (Directory.Exists session.cwd) "committed worktree survived shutdown"
                    let! _ = run tmp.Root 0 [ "clean"; "--all" ]
                    Expect.isTrue (Directory.Exists session.cwd) "commit ahead of base"
                }
            testCaseTask "daemon session routing, idle shutdown, remote, schedules, logs and deletion"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, config = provider tmp
                    use _listener = server
                    let home = tmp.Root
                    let engine = new SessionEngine(home, config)

                    use! host =
                        Host.StartAsync(
                            home,
                            engine,
                            listenTcp = IPEndPoint(IPAddress.Loopback, 0),
                            binaryHash = LocalServer.binaryHash.Value
                        )

                    let! status = run home 0 [ "server"; "status" ]

                    for key in [ "protocolVersion=1"; "binaryHash="; "activeSessions=0"; "draining=False" ] do
                        Expect.stringContains status key "health"

                    let! id = run home 0 [ "--bg"; "--cwd"; tmp.Dir "repo"; "first" ]
                    let! req = accept server
                    let! _ = readBody req

                    let! busy =
                        run home 3 [ "-p"; "--session"; id; "--output-format"; "json"; "should not steer" ]

                    Expect.equal (field "outcome" (JsonElement.Parse busy)) "SessionBusy" "busy"
                    let! _ = run home 3 [ "-p"; "--no-daemon"; "--session"; id; "locked" ]
                    let! _ = run home 1 [ "server"; "stop"; "--if-idle" ]
                    let! roots = run home 0 [ "agents" ]
                    Expect.stringContains roots id "listed"
                    Expect.stringContains roots "Working" "live"
                    reply req 200 "text/event-stream" (answer "first reply")

                    let alias = Directory.CreateSymbolicLink(tmp.Path "alias", tmp.Path "repo")

                    let connected =
                        run
                            home
                            0
                            [
                                "-p"
                                "--session"
                                id
                                "--cwd"
                                alias.FullName + "/"
                                "--output-format"
                                "json"
                                "resume"
                            ]

                    let! body = exchange server (answer "second reply")
                    Expect.stringContains body "first reply" "session history"
                    let! output = connected
                    Expect.equal (number "spentTokens" (JsonElement.Parse output)) 5L "charged current turn only"

                    let! _ = run home 1 [ "-p"; "--session"; id; "--cwd"; tmp.Root; "wrong cwd" ]

                    let limited =
                        run
                            home
                            4
                            [
                                "-p"
                                "--session"
                                id
                                "--max-tokens"
                                "5"
                                "--json-schema"
                                """{"type":"integer"}"""
                                "--fallback-model"
                                "main"
                                "--output-format"
                                "json"
                                "limited"
                            ]

                    let! structured = exchange server (answer "invalid")
                    Expect.stringContains structured "json_schema" "server structured request"
                    let! result = limited
                    Expect.equal (field "outcome" (JsonElement.Parse result)) "Exhausted" "server token budget"

                    let remote =
                        run
                            home
                            0
                            [
                                "-p"
                                "--remote"
                                $"http://{host.TcpEndpoint.Value}"
                                "--token-file"
                                tmp.Path "server.token"
                                "--session"
                                id
                                "remote"
                            ]

                    let! _ = exchange server (answer "remote reply")
                    let! text = remote
                    Expect.equal text "remote reply" "remote transport"
                    let! log = run home 0 [ "logs"; id ]
                    Expect.stringContains log "second reply" "history"
                    let! code, transcript, errors = invoke home [ "attach"; id ] "/exit\n"
                    Expect.equal code 0 errors
                    Expect.stringContains transcript "first reply" "attach history"

                    let! _ =
                        run
                            home
                            0
                            [
                                "schedules"
                                "add"
                                "--id"
                                "job"
                                "--once"
                                "2099-01-01T01:00:00Z"
                                "--readonly"
                                "task"
                            ]

                    let! jobs = run home 0 [ "schedules"; "list" ]
                    Expect.stringContains jobs "job" "schedule stored"
                    let job = run home 0 [ "schedules"; "run"; "job" ]
                    let! _ = exchange server (answer "scheduled")
                    let! jobId = job
                    let! _ = run home 0 [ "schedules"; "remove"; "job" ]
                    let! _ = run home 0 [ "stop"; jobId; "--delete" ]
                    let! report = run home 0 [ "doctor" ]
                    Expect.stringContains report "server.sock  ok" "server probe"
                    let! _ = run home 0 [ "clean"; "--session"; id ]
                    Expect.isFalse (Directory.Exists(tmp.Path("sessions/" + id))) "deleted"
                    let! _ = run home 0 [ "server"; "stop"; "--if-idle" ]
                    do! host.Completion.WaitAsync(TimeSpan.FromSeconds 5.)
                }
        ]

let tests = testList "commands" [ parsing; printTests; administration ]
