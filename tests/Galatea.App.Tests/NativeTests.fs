module Galatea.App.NativeTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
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

    let text =
        (text: string).Split('\n')
        |> Array.map (fun line ->
            if line = "" then
                line
            elif line.TrimStart().StartsWith("{") then
                match Protocol.decode 1_048_576 line with
                | Ok request -> request |> ClientProtocol.encode
                | Error _ -> line
            else
                Request.Message
                    { id = Guid.NewGuid().ToString("N")
                      session = Some selector
                      session_id = None
                      text = line
                      workdir = None
                      attachments = []
                      captures = []
                      model = None
                      reasoning_effort = None
                      context_only = false
                      capture = None }
                |> ClientProtocol.encode)
        |> String.concat "\n"

    let initialize =
        Request.Initialize("fixture-ready", Path.GetDirectoryName directory |> Option.ofObj |> Option.get)
        |> ClientProtocol.encode

    use input = new MemoryStream(Encoding.UTF8.GetBytes(initialize + "\n" + text))
    use output = new StringWriter()

    AgentHost.run directory input output CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult() |> ok

    parseLines (output.ToString())

let tests =
    testList
        "native"
        [ testList
              "unit"
              [ testCase "inline result configuration has a working default and positive override"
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
                testCase "HTTP configuration fixes non-operator identities and loopback listener"
                <| fun () ->
                    let configuration http =
                        Config.parse ("{\"model\":{\"kind\":\"stub\"},\"inputs\":{\"http\":" + http + "}}")

                    let valid =
                        configuration """{"listen":"http://127.0.0.1:7341/","principals":{"automation":"TOKEN_ENV"}}"""
                        |> ok

                    Expect.equal
                        (valid.httpInput |> Option.get).principals
                        (Map.ofList [ "automation", "TOKEN_ENV" ])
                        "configuration stores names only"

                    for invalid in
                        [ """{"listen":"http://0.0.0.0:7341/","principals":{"automation":"TOKEN_ENV"}}"""
                          """{"listen":"http://127.0.0.1:7341/","principals":{"operator":"TOKEN_ENV"}}"""
                          """{"listen":"http://127.0.0.1:7341/","principals":{}}"""
                          """{"listen":"http://127.0.0.1:7341/","principals":{"automation":"raw token"}}""" ] do
                        Expect.isError (configuration invalid) "invalid HTTP authority refused"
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
                            """{"model":{"kind":"openai-responses","model":"main","key_env":"TEST_KEY"},"presets":{"review":{"model":"review","tools":["open"],"write_scope":[],"isolated":true}}}"""
                        |> ok

                    Expect.isTrue config.presets["review"].isolated "workspace copy is explicit"
                    Expect.equal config.presets["review"].model (Some "review") "model default"
                    Expect.equal config.presets["review"].writeScope (Some []) "empty is explicitly read only"

                    for preset in
                        [ """{"workdir":"relative"}"""
                          """{"read_scope":["relative"]}"""
                          """{"model":""}"""
                          """{"provider":"another"}""" ] do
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
                                   objective = "Finish the task"
                                   deadline = "2000-01-01T00:00:00Z" |}
                            + "\n"

                        let first = run directory (message + goal)

                        let ended =
                            first
                            |> Array.filter (fun item ->
                                kind item = "goal" && item.GetProperty("state").GetString() = "failed")

                        Expect.equal ended.Length 1 "expired goal has one durable outcome"

                        Expect.equal
                            (ended[0].GetProperty("objective").GetString())
                            "Finish the task"
                            "structured authorized objective"

                        Expect.equal (ended[0].GetProperty("revision").GetInt64()) 1L "revision is explicit"
                        let repeated = run directory goal

                        Expect.isFalse
                            (repeated |> Array.exists (fun item -> kind item = "goal"))
                            "redelivery does not resend outcome"

                        let invalid =
                            JsonSerializer.Serialize
                                {| kind = "control"
                                   id = "bad"
                                   session = session
                                   control = "goal"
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
                            "next-request estimate is available"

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
