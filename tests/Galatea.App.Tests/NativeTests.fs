module Galatea.App.NativeTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private parseLines (text: string) =
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun line -> use document = JsonDocument.Parse line in document.RootElement.Clone())

let private kind (value: JsonElement) = value.GetProperty("kind").GetString()

let private run (directory: string) text =
    let selector = Guid.NewGuid().ToString("N")
    let workdir = Path.GetDirectoryName directory |> Option.ofObj |> Option.get

    let text =
        (text: string).Split('\n')
        |> Array.map (fun line ->
            if line = "" then
                line
            elif line.TrimStart().StartsWith("{") then
                match Protocol.decode 1_048_576 line with
                | Ok(Request.Message message) ->
                    Request.Message
                        { message with
                            workdir = message.workdir |> Option.orElse (Some workdir) }
                    |> ClientProtocol.encode
                | Ok request -> request |> ClientProtocol.encode
                | Error _ -> line
            else
                Request.Message
                    { id = Guid.NewGuid().ToString("N")
                      session = Some selector
                      session_id = None
                      text = line
                      workdir = Some workdir
                      attachments = []
                      captures = []
                      model = None
                      reasoning_effort = None
                      context_only = false
                      capture = None }
                |> ClientProtocol.encode)
        |> String.concat "\n"

    use input = new MemoryStream(Encoding.UTF8.GetBytes(text))
    use output = new StringWriter()

    BackendFixture.run directory input output CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult() |> ok

    parseLines (output.ToString())

let private runLifecycle scheduler transport busy cleanup token =
    AgentHost.runLifecycle scheduler (fun _ cancellation -> transport cancellation) busy cleanup token

let tests =
    testList
        "native"
        [ testList
              "unit"
              [ testCase "failed or prematurely stopped startup never accepts clients"
                <| fun () ->
                    for start in
                        [ (fun (_: CancellationToken) ->
                              Task.FromException<unit>(InvalidOperationException "recovery failed"))
                          (fun _ -> raise (InvalidOperationException "synchronous recovery failed"))
                          (fun _ -> Task.FromResult()) ] do
                        let mutable accepting = false

                        let result =
                            runLifecycle
                                start
                                (fun _ ->
                                    accepting <- true
                                    Task.FromResult())
                                (fun () -> false)
                                ignore
                                CancellationToken.None
                            |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                        Expect.isError result "startup failure is reported"
                        Expect.isFalse accepting "transport cannot announce readiness after failed recovery"

                testCase "scheduler failure stops and joins its transport before final cleanup"
                <| fun () ->
                    let scheduler =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let cancelled =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable joined = false
                    let mutable cleanups = 0
                    let mutable cleanedAfterJoin = false

                    let host =
                        runLifecycle
                            (fun _ -> scheduler.Task)
                            (fun token ->
                                task {
                                    scheduler.SetException(InvalidOperationException "scheduler failed")

                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                    with :? OperationCanceledException as failure ->
                                        cancelled.SetResult()
                                        do! release.Task
                                        joined <- true
                                        raise failure
                                })
                            (fun () -> false)
                            (fun () ->
                                cleanups <- cleanups + 1

                                if cleanups = 2 then
                                    cleanedAfterJoin <- joined)
                            CancellationToken.None

                    cancelled.Task.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()
                    Expect.isFalse host.IsCompleted "stopping waits for transport cleanup"
                    release.SetResult()
                    let result = host.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()
                    Expect.equal result (Error "scheduler failed") "the scheduler failure remains the primary error"
                    Expect.equal cleanups 2 "history cleanup runs before startup and after joined shutdown"
                    Expect.isTrue cleanedAfterJoin "transport cleanup completed before host cleanup"

                testCase "transport startup failure still joins the started scheduler"
                <| fun () ->
                    let mutable joined = false

                    let result =
                        runLifecycle
                            (fun token ->
                                task {
                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                    with :? OperationCanceledException ->
                                        ()

                                    joined <- true
                                })
                            (fun _ -> raise (InvalidOperationException "transport startup failed"))
                            (fun () -> false)
                            ignore
                            CancellationToken.None
                        |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                    Expect.equal result (Error "transport startup failed") "synchronous transport failure is preserved"
                    Expect.isTrue joined "scheduler drainage finishes before the host returns"

                testCase "stdio EOF waits for busy work and cancellation failures cannot skip scheduler join"
                <| fun () ->
                    for throwingCancellation, cancelledDrain in [ false, false; true, false; false, true ] do
                        let mutable busy = 1
                        let mutable joined = false

                        let host =
                            runLifecycle
                                (fun token ->
                                    task {
                                        use _callback =
                                            token.Register(fun () ->
                                                if throwingCancellation then
                                                    raise (InvalidOperationException "cancel callback failed"))

                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        with :? OperationCanceledException ->
                                            ()

                                        joined <- true

                                        if cancelledDrain then
                                            raise (OperationCanceledException("Drain cancellation failed", token))
                                    })
                                (fun _ -> Task.FromResult())
                                (fun () -> Volatile.Read(&busy) = 1)
                                ignore
                                CancellationToken.None

                        Expect.isFalse host.IsCompleted "EOF does not discard immediately executable work"
                        Interlocked.Exchange(&busy, 0) |> ignore
                        let result = host.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                        if throwingCancellation || cancelledDrain then
                            Expect.isError result "cancellation callback or Drain failure remains visible"
                        else
                            Expect.equal result (Ok()) "EOF ends once immediate work finishes"

                        Expect.isTrue joined "Run drainage is joined even after cancellation throws"

                testCase "external host stop succeeds without hiding scheduler failures"
                <| fun () ->
                    for schedulerFailure in [ None; Some "fault"; Some "cancellation" ] do
                        use stop = new CancellationTokenSource()
                        let mutable schedulerJoined = false
                        let mutable transportJoined = false

                        let host =
                            runLifecycle
                                (fun token ->
                                    task {
                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        with :? OperationCanceledException ->
                                            ()

                                        schedulerJoined <- true

                                        match schedulerFailure with
                                        | Some "fault" -> raise (InvalidOperationException "scheduler stop failed")
                                        | Some "cancellation" ->
                                            raise (OperationCanceledException("Drain cancellation failed", token))
                                        | _ -> ()
                                    })
                                (fun token ->
                                    task {
                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        finally
                                            transportJoined <- true
                                    })
                                (fun () -> false)
                                ignore
                                stop.Token

                        stop.Cancel()
                        let result = host.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                        match schedulerFailure with
                        | None -> Expect.equal result (Ok()) "orderly external stop is successful"
                        | Some "fault" ->
                            Expect.equal
                                result
                                (Error "scheduler stop failed")
                                "real Run failure survives concurrent external stop"
                        | _ ->
                            Expect.isError
                                result
                                "Run cancellation from recovery or Drain is not normalized by the host"

                        Expect.isTrue schedulerJoined "scheduler drainage finishes before return"
                        Expect.isTrue transportJoined "transport shutdown finishes before return"

                testCase "a pre-cancelled host never starts accepting clients"
                <| fun () ->
                    use stop = new CancellationTokenSource()
                    stop.Cancel()
                    let mutable accepting = false

                    let result =
                        runLifecycle
                            (fun _ -> Task.FromResult())
                            (fun _ ->
                                accepting <- true
                                Task.FromResult())
                            (fun () -> false)
                            ignore
                            stop.Token
                        |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                    Expect.equal result (Ok()) "already requested shutdown is not an unexpected scheduler exit"
                    Expect.isFalse accepting "pre-cancellation cannot report readiness"

                testCase "Session publication includes estimate changes and suppresses unchanged projections"
                <| fun () ->
                    let id = SessionId.derive [ "publication" ] |> ok

                    let initial: SessionSnapshot =
                        { session = SessionId.toText id
                          selector = "main"
                          title = None
                          preview = ""
                          parent = None
                          state = "idle"
                          goal = None
                          binding =
                            { model = "stub"
                              reasoning_effort = None
                              workdir = "/project"
                              tools = []
                              read_scope = []
                              write_scope = [] }
                          budget_owner = SessionId.toText id
                          budget_limit = None
                          balance = None
                          instance = "fixture"
                          revision = 0L
                          tokens_charged = 0L
                          blocked_calls = []
                          running_calls = 0
                          context =
                            { estimated_tokens = None
                              window_tokens = 1000L } }

                    let mutable current = initial
                    let published = ResizeArray<SessionSnapshot>()

                    let publish =
                        AgentHost.sessionPublisher (obj ()) (fun _ -> Some current) published.Add

                    publish id
                    current <- { current with revision = 2L }
                    publish id
                    Expect.equal published.Count 1 "a new observation alone is not broadcast again"

                    current <-
                        { current with
                            context =
                                { current.context with
                                    estimated_tokens = Some 42L } }

                    publish id
                    publish id
                    Expect.equal published.Count 2 "a prepared estimate alone publishes once"

                    Expect.equal
                        published[1].context.estimated_tokens
                        (Some 42L)
                        "the wire projection contains the new estimate"

                    current <-
                        { current with
                            context =
                                { current.context with
                                    estimated_tokens = None } }

                    publish id
                    Expect.equal published.Count 3 "invalidated estimates are explicitly withdrawn"
                    current <- { current with title = Some "Renamed" }
                    publish id
                    Expect.equal published[3].title (Some "Renamed") "metadata changes still publish"
                    publish id
                    Expect.equal published.Count 4 "unchanged metadata is suppressed"

                testCase "inline result configuration has a working default and positive override"
                <| fun () ->
                    Expect.equal (Config.parse """{"model":{"kind":"stub"}}""" |> ok).inlineResultBytes 16384L "default"

                    Expect.equal
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"inline_result_bytes":4096}}"""
                         |> ok)
                            .inlineResultBytes
                        4096L
                        "override"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"inline_result_bytes":0}}""")
                        "positive bound"
                testCase "configuration rejects removed input adapter settings"
                <| fun () ->
                    for inputs in
                        [ "null"
                          "{}"
                          """{"http":{"listen":"http://127.0.0.1:7341/","principals":{"automation":"TOKEN_ENV"}}}""" ] do
                        let parsed =
                            Config.parse ("{\"model\":{\"kind\":\"stub\"},\"inputs\":" + inputs + "}")

                        match parsed with
                        | Error reason ->
                            Expect.stringContains
                                reason
                                "Unknown configuration field: inputs"
                                "legacy fields fail explicitly"
                        | Ok _ -> failtest "Removed input configuration was accepted."
                testCase "bad frames drain to the next line without corrupting it"
                <| fun () ->
                    use input =
                        new MemoryStream(
                            [| yield! Encoding.UTF8.GetBytes "123456\nok\n"
                               yield 255uy
                               yield 10uy
                               yield! Encoding.UTF8.GetBytes "last" |]
                        )

                    let reader = LineReader(input, 4)

                    let read () =
                        reader.Read(CancellationToken.None).GetAwaiter().GetResult()

                    Expect.isError (read () |> Option.get) "oversized frame is rejected"
                    Expect.equal (read ()) (Some(Ok "ok")) "next frame remains intact"
                    Expect.isError (read () |> Option.get) "invalid UTF-8 is rejected"
                    Expect.equal (read ()) (Some(Ok "last")) "EOF completes a final frame"
                    Expect.isNone (read ()) "EOF is stable"
                testCase "compaction settings validate bounds and allow retaining zero recent turns"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"stub","context_window":20000,"max_tokens":1000},"compaction":{"threshold_tokens":12000,"keep_recent_turns":0,"max_summary_bytes":1024}}"""
                        |> ok

                    Expect.equal config.context.keepRecentTurns 0 "zero permits full compaction"
                    Expect.equal config.context.windowTokens 20000L "context window is consumed by Runtime"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"compaction":{"threshold_tokens":128000}}""")
                        "threshold must leave space"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"compaction":{"keep_recent_turns":-1}}""")
                        "negative retention is rejected"
                testCase "delegation presets accept named defaults and reject invalid authority configuration"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"openai-responses","model":"main","key_env":"TEST_KEY"},"presets":{"review":{"model":"review","tools":["open"],"write_scope":[]}}}"""
                        |> ok

                    Expect.equal config.presets["review"].model (Some "review") "model default"
                    Expect.equal config.presets["review"].writeScope (Some []) "empty is explicitly read only"

                    for preset in
                        [ """{"workdir":"relative"}"""
                          """{"read_scope":["relative"]}"""
                          """{"model":""}"""
                          """{"provider":"another"}"""
                          """{"isolated":true}"""
                          """{"isolated":false}""" ] do
                        Expect.isError
                            (Config.parse ("{\"model\":{\"kind\":\"stub\"},\"presets\":{\"review\":" + preset + "}}"))
                            "bad preset refused"
                testCase "compaction can select another model on the configured provider"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"openai-responses","model":"task-model","key_env":"TEST_KEY"},"compaction":{"model":"summary-model","context_window":64000}}"""
                        |> ok

                    let summary = config.compactionModel |> Option.get
                    Expect.equal summary.model "summary-model" "selected summary model"
                    Expect.equal summary.contextWindow 64000L "independent fit window"
                    Expect.equal summary.keyEnvironment config.model.keyEnvironment "same provider authority"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"compaction":{"context_window":64000}}""")
                        "window without selected model is rejected"
                testCase "protocol validates identity and fields"
                <| fun () ->
                    Expect.isError
                        (Protocol.decode 1024 "{\"kind\":\"message\",\"id\":\"a\",\"id\":\"b\"}")
                        "duplicate properties are rejected"

                    let missing = Protocol.decode 1024 "{\"kind\":\"message\",\"id\":\"a\"}"

                    match missing with
                    | Error problem -> Expect.equal problem.id (Some "a") "valid request id correlates the error"
                    | _ -> failtest "Missing fields were accepted"

                    Expect.isError
                        (Protocol.decode 1024 "{\"kind\":\"sessions\",\"id\":\"a\",\"extra\":0}")
                        "unknown fields are rejected" ]
          testList
              "integration"
              [ testCase "raw recall pages fit the wire limit and preserve the snapshot"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-recall-page-" + Guid.NewGuid().ToString("N"))

                    let limits =
                        { maxParts = 32
                          maxInlineUtf8Bytes = 65536L
                          maxReferencedBytes = 1048576L
                          maxPreviewUtf8Bytes = 4096L }

                    try
                        use store = Store.openDirectory directory |> ok

                        let admit id value =
                            store.AdmitMessage(
                                limits,
                                { requestId = id
                                  selector = "main"
                                  requestedWorkdir = None
                                  source =
                                    { principal = "operator"
                                      channel = "local"
                                      origin = InputOrigin.Principal }
                                  binding =
                                    { model = "fixture"
                                      dialect = "test"
                                      reasoningEffort = None
                                      workingDirectory = directory
                                      tools = Set.empty
                                      readScope = []
                                      writeScope = [] }
                                  content = Content.text limits value |> ok }
                            )
                            |> ok

                        let receipts = [ for i in 1..32 -> admit (string i) (String('\\', 32000)) ]
                        let mutable cursor: string option = None
                        let mutable reading = true
                        let mutable pages = 0
                        let ids = ResizeArray<string>()
                        let mutable snapshot = None

                        while reading do
                            Expect.isLessThan pages 32 "each page advances"

                            let request =
                                JsonSerializer.SerializeToElement
                                    {| id = "recall-page"
                                       page_size = 32
                                       max_bytes = 16384
                                       record_kind = "input"
                                       cursor = cursor |> Option.toObj |}

                            let page = RecallTool.query store receipts.Head.session request |> ok
                            let wire = Protocol.encode (Notification.Query("recall", "recall-page", page))

                            Expect.isLessThanOrEqual
                                (Utf8.byteCount wire)
                                ClientLimits.maxObjectUtf8Bytes
                                "encoded notification fits"

                            let entries = page.GetProperty("entries").EnumerateArray() |> Seq.toList
                            Expect.isNonEmpty entries "byte limiting never skips a matching record"
                            let currentSnapshot = page.GetProperty("snapshot").GetInt64()

                            if pages = 0 then
                                Expect.isLessThan entries.Length 32 "escaping forces a smaller page"
                                snapshot <- Some currentSnapshot
                                admit "later" "outside the snapshot" |> ignore
                            else
                                Expect.equal (Some currentSnapshot) snapshot "pagination keeps the initial snapshot"

                            entries
                            |> List.iter (fun entry ->
                                ids.Add(entry.GetProperty("id").GetString() |> Option.ofObj |> Option.get))

                            cursor <- page.GetProperty("cursor").GetString() |> Option.ofObj
                            reading <- cursor.IsSome
                            pages <- pages + 1

                        Expect.equal
                            (Seq.toList ids)
                            (receipts |> List.map (fun receipt -> InputId.toText receipt.input))
                            "pages return each original record once"
                    finally
                        if Directory.Exists directory then
                            Directory.Delete(directory, true) ]
          testList
              "e2e"
              [ testCase "host fixture drains concurrent replies before closing the store"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-eof-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory directory |> ignore

                    try
                        let messages =
                            [ 1..32 ]
                            |> List.map (fun index ->
                                JsonSerializer.Serialize
                                    {| kind = "message"
                                       id = string index
                                       session = string index
                                       text = "Reply " + string index |})
                            |> String.concat "\n"

                        let notifications = run directory (messages + "\n")
                        let replies = notifications |> Array.filter (fun item -> kind item = "reply")

                        Expect.equal
                            replies.Length
                            32
                            "every accepted conversation reaches its reply before the fixture exits"

                        Expect.equal
                            (replies
                             |> Array.map (fun item -> item.GetProperty("session").GetString())
                             |> Array.distinct
                             |> Array.length)
                            32
                            "all conversations are represented"
                    finally
                        Directory.Delete(directory, true)
                testCase "goal controls produce durable structured outcomes and reject ambiguous clearing"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-goal-client-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory directory |> ignore

                    try
                        let message =
                            """{"kind":"message","id":"start","session":"main","text":"Work."}""" + "\n"

                        let session =
                            SessionId.derive [ "operator"; "local"; "main" ] |> ok |> SessionId.toText

                        let goal =
                            JsonSerializer.Serialize
                                {| kind = "control"
                                   id = "goal"
                                   session = session
                                   control = "goal"
                                   expected_revision = 0L
                                   objective = "Finish the task"
                                   deadline = "2000-01-01T00:00:00Z" |}
                            + "\n"

                        let first = run directory (message + goal)

                        let outcomes notifications =
                            notifications
                            |> Array.choose (fun item ->
                                if kind item = "session" then
                                    match item.TryGetProperty "goal" with
                                    | true, goal when
                                        goal.ValueKind = JsonValueKind.Object
                                        && goal.GetProperty("state").GetString() = "failed"
                                        ->
                                        Some goal
                                    | _ -> None
                                else
                                    None)

                        let ended = outcomes first
                        Expect.isNonEmpty ended "Session snapshots publish the committed failure"
                        let outcome = Array.last ended

                        Expect.equal
                            (outcome.GetProperty("objective").GetString())
                            "Finish the task"
                            "structured authorized objective"

                        Expect.equal (outcome.GetProperty("revision").GetInt64()) 1L "revision is explicit"
                        let repeated = run directory goal
                        let restored = outcomes repeated
                        Expect.isNonEmpty restored "reconnection restores the terminal goal from its Session"

                        Expect.equal
                            ((Array.last restored).GetRawText())
                            (outcome.GetRawText())
                            "redelivery does not change the recorded outcome"

                        let stale = goal.Replace("\"id\":\"goal\"", "\"id\":\"stale-goal\"")
                        let conflict = run directory stale

                        Expect.isTrue
                            (conflict
                             |> Array.exists (fun item ->
                                 kind item = "problem" && item.GetProperty("id").GetString() = "stale-goal"))
                            "an unseen revision is refused through the client protocol"

                        let invalid =
                            JsonSerializer.Serialize
                                {| kind = "control"
                                   id = "bad"
                                   session = session
                                   control = "goal"
                                   expected_revision = 0L
                                   clear = true
                                   objective = "Cannot coexist" |}
                            + "\n"

                        let rejected = run directory invalid

                        Expect.isTrue
                            (rejected
                             |> Array.exists (fun item ->
                                 kind item = "problem" && item.GetProperty("id").GetString() = "bad"))
                            "ambiguous goal control is rejected"

                        let query =
                            run directory ("""{"kind":"sessions","id":"snapshot"}""" + "\n")
                            |> Array.find (fun item -> kind item = "sessions")

                        Expect.equal
                            ((query.GetProperty("items").GetProperty("entries").EnumerateArray() |> Seq.head)
                                .GetProperty("goal")
                                .GetProperty("state")
                                .GetString())
                            "failed"
                            "reconnection query includes recorded goal"
                    finally
                        Directory.Delete(directory, true)
                testCase "reconnect snapshots expose execution state and queries do not schedule work"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-snapshot-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory directory |> ignore

                    try
                        let first =
                            run directory ("""{"kind":"message","id":"start","session":"main","text":"hello"}""" + "\n")

                        let settled =
                            first |> Array.filter (fun item -> kind item = "session") |> Array.last

                        Expect.equal
                            (settled.GetProperty("state").GetString())
                            "idle"
                            "live snapshot reaches idle after reply delivery"

                        Expect.equal (settled.GetProperty("running_calls").GetInt32()) 0 "no running Calls remain"

                        Expect.equal
                            (settled.GetProperty("binding").GetProperty("model").GetString())
                            "stub"
                            "binding is visible"

                        Expect.isTrue
                            (settled.GetProperty("context").GetProperty("estimated_tokens").GetInt64() > 0L)
                            "the latest prepared request estimate remains available while idle"

                        let budget =
                            """{"kind":"control","id":"budget","session":"main","control":"budget","tokens":1000}"""

                        run directory (budget + "\n") |> ignore

                        let records () =
                            use store = Store.openDirectory (Path.Combine(directory, "store")) |> ok
                            let session = store.Sessions() |> ok |> List.exactlyOne

                            (store.Calls() |> ok).Length,
                            (store.Attempts() |> ok).Length,
                            store.PendingInputs session.id
                            |> ok
                            |> List.map (fun (input: Input) -> input.id)

                        let before = records ()

                        let replies =
                            run
                                directory
                                ("""{"kind":"sessions","id":"list"}"""
                                 + "\n"
                                 + """{"kind":"recall","id":"history","session":"main","page_size":2}"""
                                 + "\n")

                        let snapshot = replies |> Array.find (fun item -> kind item = "session")

                        Expect.equal
                            (snapshot.GetProperty("balance").GetInt64())
                            1000L
                            "reconnect includes remaining budget"

                        Expect.equal (snapshot.GetProperty("blocked_calls").GetArrayLength()) 0 "blockers are explicit"
                        let listed = replies |> Array.find (fun item -> kind item = "sessions")

                        Expect.equal
                            (listed.GetProperty("id").GetString())
                            "list"
                            "query correlation survives reconnect"

                        let recalled = replies |> Array.find (fun item -> kind item = "recall")

                        Expect.equal
                            (recalled.GetProperty("id").GetString())
                            "history"
                            "selector-based recall is correlated"

                        Expect.equal (records ()) before "queries do not write Inputs, Calls, or Attempts"

                        Expect.isFalse
                            (replies |> Array.exists (fun item -> kind item = "reply" || kind item = "delta"))
                            "queries never invoke the model"
                    finally
                        Directory.Delete(directory, true)
                testCase "host fixture redelivery returns one durable receipt and one reply"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-host-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory directory |> ignore

                    try
                        let message =
                            "{\"kind\":\"message\",\"id\":\"request\",\"session\":\"main\",\"text\":\"你好\"}\n"

                        let first = run directory (message + message)
                        let accepted = first |> Array.filter (fun value -> kind value = "accepted")
                        Expect.equal accepted.Length 2 "both deliveries have receipts"

                        Expect.equal
                            (accepted[0].GetRawText())
                            (accepted[1].GetRawText())
                            "redelivery returns original identity and position"

                        let replies = first |> Array.filter (fun value -> kind value = "reply")
                        Expect.equal replies.Length 1 "duplicate input does not execute again"

                        Expect.equal
                            (replies[0].GetProperty("text").GetString())
                            "你好"
                            "Unicode reply survives persistence and framing"

                        let reopened = run directory message

                        Expect.isFalse
                            (reopened |> Array.exists (fun value -> kind value = "reply"))
                            "reopening does not redeliver replies"

                        let conflict = run directory (message.Replace("你好", "changed"))

                        Expect.isTrue
                            (conflict |> Array.exists (fun value -> kind value = "problem"))
                            "conflicting request is refused"
                    finally
                        Directory.Delete(directory, true) ] ]
